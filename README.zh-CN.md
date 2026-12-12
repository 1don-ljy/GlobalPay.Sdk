# GlobalPay SDK 2.0

[English](README.md) | **简体中文**

接入 Airwallex、MoMo 和 ZaloPay 时，业务服务只注入 **`IPaymentGateway`**。可以在启动时注册多个固定商户，也可以让网关按订单读取数据库配置，二者共用同一套下单、查单、退款和通知接口。

**从 1.x 升级需要修改调用代码并重新编译。** 先读[迁移指南](MIGRATION.md)，再看[架构设计](docs/dynamic-multi-merchant.md)和[兼容性评审](docs/payment-gateway-v2-impact.md)。SDK 支持 .NET Framework 4.6.2、.NET Standard 2.0 和 .NET 8。

| NuGet 包 | 用途 |
| --- | --- |
| GlobalPay.Core | 金额、商户绑定、路由、版本缓存、HTTP 传输和签名工具 |
| GlobalPay.Extensions.DependencyInjection | 可选的 DI 集成，含命名 HTTP 客户端和配置读取作用域 |
| GlobalPay.Providers.Airwallex | PaymentIntent、代收账户、退款通知、支付方式与银行查询 |
| GlobalPay.Providers.Momo | MoMo v2 支付、退款和 IPN 验签 |
| GlobalPay.Providers.ZaloPay | 建单、回调、退款预校验和结果核对 |

按需引用渠道包，所有 GlobalPay 包统一使用 `2.0.0`。可从源码执行 `dotnet pack GlobalPay.sln -c Release -o artifacts/sdk`，将输出目录作为本地 NuGet 源。以下六段 C# 示例可以合并编译，使用了三个渠道和 DI 包。

## 一次注册多个 Airwallex

商户数少且随部署更新时，每个注册调用一次 `AddAirwallex(options)`。以下两个沙箱注册位于默认租户 `default`。从服务端的密钥存储读取两个商户各自的凭据。

```csharp
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using GlobalPay;
using GlobalPay.DependencyInjection;
using GlobalPay.Providers.Airwallex;
using GlobalPay.Providers.Momo;
using GlobalPay.Providers.ZaloPay;
using Microsoft.Extensions.DependencyInjection;

public static partial class Examples
{
    public static void Fixed(IServiceCollection services, Func<string, string> secret)
    {
        AirwallexOptions Options(string shop) => new()
        {
            ProviderKey = new PaymentProviderKey(shop), UseSandbox = true,
            ClientId = secret(shop + "/client-id"), ApiKey = secret(shop + "/key"),
            EnableWebhooks = false
        };
        services.AddGlobalPay()
            .AddAirwallex(Options("awx-hk"))
            .AddAirwallex(Options("awx-sg"));
    }
}
```

同一租户、同一环境内，注册键会去除首尾空格并忽略大小写。简写注册使用规范化的注册键作为稳定注册 ID。要指定租户、稳定 ID 或状态，可用下一段的显式绑定重载。固定配置在注册时复制，轮换凭据需要重建网关。

## 数据库商户和混合部署

**数据库里有多少商户，启动时都只需为每种渠道注册一次工厂。** 宿主实现 `IPaymentConfigurationStore`，通过 `AddScoped` 提供实例。以下两种启动方式任选其一。独立构建器传入的 Store 由宿主管理，须支持并发。

```csharp
public static partial class Examples
{
    public static void FromDatabase<TStore>(IServiceCollection services,
        Func<IServiceProvider, TStore> open) where TStore : class, IPaymentConfigurationStore
    {
        services.AddScoped(open);
        services.AddGlobalPay()
            .AddAirwallex()
            .AddMomo()
            .AddZaloPay()
            .UseConfigurationStore<TStore>();
    }

    public static IPaymentGateway Mixed(IPaymentConfigurationStore store, AirwallexOptions hk)
    {
        var binding = new PaymentBinding(new PaymentAddress("tenant-a", hk.UseSandbox, hk.ProviderKey),
            "reg-hk-001", PaymentProviders.Airwallex, hk.ClientId, hk.OnBehalfOfAccountId);
        return new PaymentGatewayBuilder()
            .AddAirwallex(binding, hk)
            .AddAirwallex()
            .UseConfigurationStore(store)
            .Build();
    }
}
```

启动时解析网关并调用 `await gateway.ValidateConfigurationAsync(ct)`。混合部署会逐一核对固定地址是否也存在于外部存储。配置写入端也要保留这些地址，避免运行中形成双重归属。仅固定注册无需访问数据库。

| 读取 | 宿主职责 |
| --- | --- |
| `GetRevisionAsync` | 按租户、环境、注册键读取同一版本的身份、状态、版本号和描述符，缺失返回 `null`，故障抛异常 |
| `LoadAsync` | 以完整绑定和预期版本为条件读取配置，版本已变返回 `null`。仅在这里解析密钥引用并构造对应渠道的不可变配置 |
| 可选的 `IPaymentRegistrationDirectory.GetPageAsync` | 路由、枚举和聚合需要同一快照的授权分页。只按键选择商户可以省略目录 |

参考 [Airwallex SQLite 实现](samples/Host/SqliteAirwallexStore.cs)和[双节点测试](tests/GlobalPay.UnitTests/SqliteMerchantStoreTests.cs)。样例只存版本化密钥引用，默认关闭回调。外部来源默认每次操作核验元数据，同版本复用实例和令牌。变更后递增版本，提交后在各节点调用 `IMerchantCacheInvalidator.Invalidate(address, revision)`。设置正数 `MetadataLifetime` 会允许短暂使用旧配置。`Draining` 拒绝新支付，仍可核对原单。`Revoked` 拒绝使用这份配置。

## 选商户、预留、下单和查单

服务端授权后构造 `PaymentScope`，例如 `new PaymentScope(PaymentScope.DefaultTenant, true, new[] { new PaymentProviderKey("awx-hk") })`。允许列表为空时禁止所有键，省略时允许整个租户和环境。不要从客户端接收可直接执行的绑定。

先查已保存的尝试，命中就按原绑定对账。新尝试使用稳定且符合渠道格式的编号，Airwallex 可使用 UUID。示例中的 `tryReserve` 在事务中以唯一约束保存绑定、版本、有效产品、金额币种、业务订单号及请求编号，只有首次预留提交成功才返回 `true`。自动路由可改传产品、钱包等条件，多个同渠道商户匹配时需缩小授权范围或指定键。

```csharp
public static partial class Examples
{
    public static async Task<PaymentResult> PayAsync(IPaymentGateway gateway, PaymentScope scope,
        PaymentProviderKey authorizedKey, string order, string savedAttempt, Money amount,
        Func<PaymentSelection, CancellationToken, Task<bool>> tryReserve, CancellationToken ct)
    {
        var request = new CreatePaymentRequest
        {
            MerchantOrderId = order, PaymentAttemptId = savedAttempt, Amount = amount
        };
        var choice = await gateway.ResolveBindingAsync(scope,
            new PaymentRouteCriteria { ProviderKey = authorizedKey }, request, ct);

        if (choice.Binding.ChannelKey == PaymentProviders.ZaloPay)
        {
            var id = await gateway.GenerateZaloPayOrderIdAsync(choice.Binding, savedAttempt, ct);
            choice = choice with { Request = choice.Request with { ProviderOrderId = id } };
        }
        if (!await tryReserve(choice, ct))
            throw new InvalidOperationException("Reconcile the existing payment attempt.");
        return await gateway.CreatePaymentAsync(choice.Binding, choice.Request, ct);
    }

    public static Task<PaymentResult> QueryAsync(IPaymentGateway gateway, PaymentBinding saved,
        string order, PaymentIdentifiers ids, Money expected, CancellationToken ct) =>
        gateway.QueryPaymentAsync(saved, new QueryPaymentRequest
        {
            MerchantOrderId = order, Payment = ids, ExpectedAmount = expected
        }, ct);
}
```

保存返回的 `Identifiers`。查单和退款都从原单恢复绑定。超时或取消后保留预留并对账，不能改走其他商户。Airwallex 请求号和 PaymentIntent ID 要分开保存。MoMo 也要区分业务订单号、`orderId`、`requestId` 和成功交易的 `transId`。

## 退款与跨日查询

先检查已有退款预留和原单归属。越南渠道需要已确认的交易号。示例假设业务退款号符合各渠道的格式，`tryReserve` 同时检查币种、原子占用可退余额并保存渠道请求号。

```csharp
public static partial class Examples
{
    public static async Task<RefundResult> RefundAsync(IPaymentGateway gateway, PaymentBinding saved,
        string order, PaymentIdentifiers paid, string refund, Money amount,
        Func<RefundRequest, CancellationToken, Task<bool>> tryReserve, CancellationToken ct)
    {
        bool zalo = saved.ChannelKey == PaymentProviders.ZaloPay;
        var request = new RefundRequest
        {
            Binding = saved, MerchantOrderId = order, MerchantRefundId = refund,
            Payment = paid, RefundAmount = amount,
            ProviderRefundRequestId = zalo
                ? await gateway.GenerateZaloPayRefundRequestIdAsync(saved, refund, ct)
                : refund
        };
        if (zalo) await gateway.ValidateZaloPayRefundAsync(saved, request, ct);
        if (!await tryReserve(request, ct))
            throw new InvalidOperationException("Reconcile the existing refund.");
        return await gateway.RefundAsync(saved, request, ct);
    }

    public static Task<RefundQueryResult> QueryZaloPayRefundAsync(IPaymentGateway gateway,
        PaymentBinding saved, string refund, string savedRequestId, CancellationToken ct) =>
        gateway.QueryRefundAsync(saved, new QueryRefundRequest
        {
            Binding = saved, MerchantRefundId = refund, ProviderRefundRequestId = savedRequestId
        }, ct);
}
```

ZaloPay 受理后保持 `Pending`，跨越越南当地零点仍使用原 `m_refund_id` 查询。未确认的结果保留额度，渠道没有确认金额时 `ConfirmedAmount` 为 `null`。参见 [SQLite 宿主的预留、重启恢复、去重和历史分区迁移](samples/Host/ZaloPayHost.cs)。

## 回调

多商户接入可参考 [Webhook 架构提案](docs/webhook-architecture.md)和[渠道差异与兼容性评审](docs/webhook-compatibility-review.md)。2.0.0 已支持按绑定验签，远程订阅管理仍处于设计阶段。

用服务端保存的端点映射确定唯一绑定，传入原始请求字节和请求头。Airwallex 外部商户启用回调时需要订阅密钥、绑定账户和正的时间容差。MoMo 和 ZaloPay 外部商户建单前需在配置中固定 HTTPS 通知地址。

```csharp
public static partial class Examples
{
    public static async Task ReceiveAsync(IPaymentGateway gateway, PaymentBinding endpoint,
        WebhookRawContext raw, Func<PaymentBinding, WebhookEvent, Task> recordPayment,
        Func<PaymentBinding, RefundNotification, Task> recordRefund,
        Func<PaymentBinding, WebhookNotification, Task> recordOther, CancellationToken ct)
    {
        var notification = await gateway.VerifyNotificationAsync(endpoint, raw, ct);
        switch (notification)
        {
            case PaymentNotification p: await recordPayment(endpoint, p.Payment); break;
            case RefundNotification r: await recordRefund(endpoint, r); break;
            default: await recordOther(endpoint, notification); break;
        }
    }
}
```

验签后仍须核对原单、收款主体、金额与币种。以租户、环境、注册 ID 和事件 ID 去重，在一个事务中更新状态并写入履约任务。未知事件留作审计，不能触发履约。

## 收银台和渠道扩展

```csharp
public static partial class Examples
{
    public static async Task<IReadOnlyList<AirwallexBankInfo>> BanksAsync(IPaymentGateway gateway,
        PaymentScope scope, PaymentProviderKey key, CancellationToken ct)
    {
        var registration = await gateway.GetRegistrationAsync(scope, key, ct);
        return await gateway.GetAirwallexBanksAsync(registration.Binding, "online_banking", "VN", ct);
    }

    public static Task<PaymentMethodReport> MethodsAsync(IPaymentGateway gateway,
        PaymentScope scope, Money amount, CancellationToken ct) =>
        gateway.GetPaymentMethodsReportAsync(scope, new AvailablePaymentMethodsQuery { Amount = amount }, ct);
}
```

用 `IsComplete` 和 `BindingFailures` 判断结果是否完整。`GetAllAvailablePaymentMethodsAsync` 遇到首个渠道错误就抛出异常。按选中的注册把 `Category` 和 `MethodCode` 分别传给 `PreferredMethod` 和 `PaymentMethodCode`。Airwallex 收银台还需使用 `NextAction.PaymentMethodCode` 和客户端密钥。避免记录密钥或原始回调。

## 在 Windows x64 上验证

使用带完整历史的 Git 仓库，安装 .NET SDK、.NET 8 运行时和 Visual Studio C++ 桌面开发工具。在根目录用 PowerShell 7 执行以下命令。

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

[工程规范](AGENTS.md)说明了依赖和 AOT 要求。离线验证使用模拟渠道，正式切流前仍需逐商户完成沙箱交易、回调和回滚演练。
