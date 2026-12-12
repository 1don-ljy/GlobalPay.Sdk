# GlobalPay SDK

[English](README.md) | **简体中文**

GlobalPay 支持在 .NET Framework 4.6.2、.NET Standard 2.0 和 .NET 8 上接入 Airwallex、MoMo 和 ZaloPay。按需安装对应的渠道包即可。SDK 管理配置快照和 HTTP 连接池，并为每个注册实例单独缓存访问令牌。业务系统负责保存交易记录、对账和履约。

**从旧版升级？** 启用 ZaloPay 退款前，请先阅读[升级说明](MIGRATION.md)。渠道受理退款后，退款状态仍为 `Pending`，需要通过退款查询确认最终结果。

接入多个商户时，可参考[现版启动注册示例与 2.0 统一网关设计](docs/dynamic-multi-merchant.md)和[现有架构影响与兼容性评审](docs/payment-gateway-v2-impact.md)。运行时动态配置仍处于提案阶段。

| NuGet 包 | 功能 |
| --- | --- |
| GlobalPay.Core | 金额与币种、支付接口、商户注册表、路由、HTTP 传输和 HMAC 工具 |
| GlobalPay.Extensions.DependencyInjection | 命名 HTTP 客户端和依赖注入注册 |
| GlobalPay.Providers.Airwallex | 支付意图（PaymentIntent）、关联账户代收、退款事件和收银台配置 |
| GlobalPay.Providers.Momo | MoMo v2 支付、退款和异步支付通知（IPN）验签 |
| GlobalPay.Providers.ZaloPay | 建单、回调、退款提交和退款结果核对 |

## 注册支付渠道

本文的 C# 示例可以按顺序放在同一个文件中编译。请从业务系统的密钥存储中读取凭据。每个商户在不同环境下都应使用独立的注册键，键名不区分大小写。轮换凭据时，请重新创建注册实例。使用依赖注入时，建议在应用启动阶段解析 `IPaymentGateway`，以便尽早发现注册错误。

```csharp
using GlobalPay;
using GlobalPay.DependencyInjection;
using GlobalPay.Providers.Airwallex;
using GlobalPay.Providers.Momo;
using GlobalPay.Providers.ZaloPay;
using Microsoft.Extensions.DependencyInjection;

public static partial class Examples
{
    public static void Register(IServiceCollection services, Func<string, string> secret,
        TimeSpan deliveryTolerance, int zaloAppId)
    {
        services.AddGlobalPay(http => http.Timeout = TimeSpan.FromSeconds(30))
            .AddAirwallex(o =>
            {
                o.ClientId = secret("AWX_CLIENT");
                o.ApiKey = secret("AWX_API_KEY");
                o.EnableWebhooks = true;
                o.WebhookSecret = secret("AWX_WEBHOOK_SECRET");
                o.WebhookAccountId = secret("AWX_WEBHOOK_ACCOUNT");
                o.WebhookTimestampTolerance = deliveryTolerance;
                o.CheckoutMethodCodes = new[] { "card" };
            })
            .AddMomo(o =>
            {
                o.PartnerCode = secret("MOMO_PARTNER");
                o.AccessKey = secret("MOMO_ACCESS");
                o.SecretKey = secret("MOMO_SECRET");
            })
            .AddZaloPay(o =>
            {
                o.AppId = zaloAppId;
                o.Key1 = secret("ZALO_KEY1");
                o.Key2 = secret("ZALO_KEY2");
            });
    }

    public static IPaymentGateway Standalone(ZaloPayOptions merchant) =>
        new PaymentGatewayBuilder().AddZaloPay(merchant).Build();
}
```

各渠道默认使用沙箱环境。如果 Airwallex 实例只调用支付 API，可以不配置回调密钥，或设置 `EnableWebhooks = false`。平台代收时，在注册配置中指定 `OnBehalfOfAccountId`。如果业务系统按请求授权不同的代收账户，请保存本次选定的账户，并在查单和退款时传入原交易的账户信息。

## 创建支付和查单

**发送请求前**，请保存商户注册键、环境、业务订单号、付款尝试号、渠道请求号或订单号，以及原始金额和币种。下面的 MoMo 示例使用已保存的付款尝试号作为渠道订单号。按规则路由时，先选定并保存注册键，再发起支付。请求超时后，仍使用原注册键查单。

```csharp
public static partial class Examples
{
    public static PaymentProviderKey ChooseMoMo(IPaymentGateway gateway, Money amount) =>
        gateway.ResolveProviderKey(new PaymentRouteCriteria
        {
            CountryCode = "VN", Amount = amount, UseSandbox = true,
            PaymentMethod = PaymentMethodType.Wallet, WalletBrand = "momo"
        });

    public static async Task<PaymentResult> SubmitAsync(IPaymentGateway gateway,
        PaymentProviderKey savedKey, string order, string attempt, decimal savedVnd,
        string returnUrl, string notifyUrl, Action<string> showCheckout)
    {
        var created = await gateway.CreatePaymentAsync(savedKey, new CreatePaymentRequest
        {
            MerchantOrderId = order, PaymentAttemptId = attempt, ProviderRequestId = attempt,
            Amount = Money.FromMajorExact(savedVnd, Currency.VND),
            PreferredMethod = PaymentMethodType.Wallet, ReturnUrl = returnUrl, NotifyUrl = notifyUrl
        });
        if (created.Status == PaymentStatus.RequiresAction &&
            created.NextAction.ActionType == NextActionType.RedirectUrl)
            showCheckout(created.NextAction.RedirectUrl!);
        return created;
    }

    public static Task<PaymentResult> QueryAsync(IPaymentGateway gateway, PaymentIdentifiers saved,
        string order, Money original) =>
        gateway.QueryPaymentAsync(saved.ProviderKey, new QueryPaymentRequest
        {
            MerchantOrderId = order, Payment = saved, ExpectedAmount = original
        });
}
```

建单成功返回后，请保存 `created.Identifiers`。如果响应丢失，请从发送前保存的记录恢复交易信息。对于 Airwallex，如果尚未拿到 PaymentIntent ID，重试时应复用原来的 `ProviderRequestId`（UUID），并保持请求内容一致。处于 `Authorized`、`Pending` 或 `RequiresAction` 状态的订单不能触发履约。

## 回调验签与处理

在服务端把回调地址绑定到商户注册键，并保留原始请求字节。如果自动识别匹配到多个实例，SDK 会拒绝处理。下面的 MoMo 示例使用业务系统保存的渠道订单号和原始金额核对回调，并通过 `applyOnce` 在一个事务中写入处理结果。事务提交后再向渠道返回确认。

```csharp
public static partial class Examples
{
    public static async Task<int> HandleMoMoAsync(IPaymentGateway gateway, PaymentProviderKey boundKey,
        ReadOnlyMemory<byte> bytes, IReadOnlyDictionary<string, string> headers,
        string savedOrderId, Money original, Func<WebhookEvent, Task> applyOnce)
    {
        var input = new WebhookRawContext { RawBody = bytes, Headers = headers };
        var evt = await gateway.VerifyAndParseWebhookAsync(boundKey, input);
        if (evt.ProviderKey != boundKey || evt.Identifiers?.ProviderOrderId != savedOrderId ||
            evt.Amount != original)
            throw new InvalidOperationException("回调中的商户、订单号或金额与原订单不符。");
        if (evt.PaymentStatus == PaymentStatus.Succeeded &&
            string.IsNullOrWhiteSpace(evt.Identifiers?.ProviderTransactionId))
            throw new InvalidOperationException("缺少渠道成交流水号。");
        // 在同一事务中，按环境、商户注册键和 EventId 去重，防止状态回退。
        // 只有已确认支付的订单才能写入履约队列，每个订单只写入一次。
        await applyOnce(evt);
        return evt.RecommendedAckStatusCode;
    }

    public static Task<WebhookNotification> VerifyAirwallexAsync(IPaymentGateway gateway,
        PaymentProviderKey boundKey, WebhookRawContext input) =>
        gateway.GetProvider<IWebhookNotificationProvider>(boundKey).VerifyNotificationAsync(input);
}
```

Airwallex 的 `PaymentNotification` 和 `RefundNotification` 应分别更新支付记录和退款记录。收到验签通过的 `UnsupportedNotification` 时，可以记录事件并向渠道确认接收，保持交易状态不变。验签失败时应按失败流程处理。如果使用仅处理支付的回调接口，收到已验签的非支付事件时会抛出 `NonPaymentWebhookException`。

## ZaloPay 退款与查询

[SQLite 宿主示例](samples/Host/ZaloPayHost.cs) 演示了如何在发送前保存交易、核对订单、对回调事件去重、写入待履约任务，以及在并发退款时预留可退额度。[生命周期测试](tests/GlobalPay.UnitTests/HostLifecycleTests.cs) 使用模拟 HTTP 响应。业务系统负责定期查询待确认的交易并安排人工复核。

```csharp
public static partial class Examples
{
    public static async Task<RefundResult?> SubmitRefundAsync(IPaymentGateway gateway,
        PaymentIdentifiers confirmed, string order, string refund, Money amount,
        Func<RefundRequest, Task<bool>> reserveAndSaveOnce)
    {
        var provider = gateway.GetProvider<ZaloPayPaymentProvider>(confirmed.ProviderKey);
        var request = new RefundRequest
        {
            MerchantOrderId = order, MerchantRefundId = refund, Payment = confirmed,
            RefundAmount = amount, ProviderRefundRequestId = provider.GenerateRefundRequestId(refund)
        };
        // 仅在首次成功预留额度后提交退款。重复请求使用已保存的渠道退款号查单。
        if (!await reserveAndSaveOnce(request)) return null;
        return await provider.RefundAsync(request);
    }

    public static Task<RefundQueryResult> ReconcileAsync(IPaymentGateway gateway,
        PaymentProviderKey savedKey, string merchantRefundId, string savedChannelId) =>
        gateway.GetProvider<IRefundQueryProvider>(savedKey).QueryRefundAsync(new QueryRefundRequest
        {
            MerchantRefundId = merchantRefundId, ProviderRefundRequestId = savedChannelId
        });
}
```

即使已过越南当地零点，查询退款时也要使用首次保存的 `m_refund_id`。如果退款仍在处理、查无记录、结果互相矛盾或尚未核实，请保留已占用的退款额度，并记录渠道返回的原始状态码。渠道未提供确认金额时，`ConfirmedAmount` 为 `null`。

## 收银台与诊断

从同一商户注册实例返回的支付方式中选取 `Category` 和 `MethodCode`，分别传给下单请求的 `PreferredMethod` 和 `PaymentMethodCode`。使用 Airwallex 时，将 `NextAction.PaymentMethodCode` 和客户端密钥一起传给客户端收银台。如果允许展示部分渠道的支付方式，请调用 `GetPaymentMethodsReportAsync`，先检查 `IsComplete` 和 `Failures`。原有的 `GetAllAvailablePaymentMethodsAsync` 遇到首个错误就会抛出异常。

```csharp
public static partial class Examples
{
    public static Task<IReadOnlyList<AirwallexBankInfo>> BanksAsync(IPaymentGateway gateway,
        PaymentProviderKey key) =>
        gateway.GetProvider<IAirwallexPaymentProvider>(key)
            .GetAvailableBanksAsync("online_banking", countryCode: "VN");
}
```

## 在 Windows x64 上构建与验证

请安装 .NET SDK、.NET 8 运行时和 Visual Studio 的 C++ 桌面开发工具。在仓库根目录打开 PowerShell 7，运行以下命令。普通、裁剪和 Native AOT 三种模式下的冒烟测试程序都应返回退出码 0。

```powershell
dotnet build GlobalPay.sln -c Release
dotnet test tests/GlobalPay.UnitTests/GlobalPay.UnitTests.csproj -c Release
./eng/Verify-Readme.ps1
./eng/Verify-Packages.ps1
$smoke = "tests/GlobalPay.AotSmokeTest/GlobalPay.AotSmokeTest.csproj"
dotnet run --project $smoke -c Release
dotnet publish $smoke -c Release -r win-x64 --self-contained true -p:SmokePublishMode=Trimmed -o artifacts/smoke/trim
& ./artifacts/smoke/trim/GlobalPay.AotSmokeTest.exe
dotnet publish $smoke -c Release -r win-x64 --self-contained true -p:SmokePublishMode=NativeAot -o artifacts/smoke/aot
& ./artifacts/smoke/aot/GlobalPay.AotSmokeTest.exe
```

依赖关系、序列化和代码贡献规范见 [AGENTS.md](AGENTS.md)。离线测试用于验证 SDK 行为，发布前还需在商户沙箱中验证完整交易流程。
