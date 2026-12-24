# GlobalPay SDK 2.1 预览版

[English](README.md) | **简体中文**

[单商户接入](#单商户快速接入) · [多商户配置](#数据库商户和混合部署) · [渠道能力](#查询商户可用的渠道能力) · [预留与恢复](#选商户预留下单和查单) · [确认与取消](#实扣金额与授权确认) · [退款](#退款与跨日查询) · [回调](#回调) · [并发实测](docs/benchmarks/README.md) · [本地验证](#在-windows-x64-上验证)

接入 Airwallex、MoMo 和 ZaloPay 时，业务服务只注入 **`IPaymentGateway`**。可以在启动时注册多个固定商户，也可以让网关按订单读取数据库配置，二者共用同一套下单、查单、退款和通知接口。

**从 1.x 升级需要修改调用代码并重新编译。** 从 2.0 或早期预览版升级时，先按[迁移指南](MIGRATION.md)核对未发送的预留、在途退款和手动授权。可查阅[架构设计](docs/dynamic-multi-merchant.md)与[接口兼容性评审](docs/payment-gateway-v2-impact.md)。五个包均提供 .NET Framework 4.6.2、.NET Standard 2.0 和 .NET 8 三组程序集。

**.NET 6 和 .NET 10 宿主**可直接引用相同版本的 NuGet 包。Windows x64 的[包消费测试](eng/Verify-PackageRuntimes.ps1)验证 .NET 6.0.36 选择 `netstandard2.0`，.NET 10 选择 `net8.0` 并通过 Native AOT。微软已于 2024 年 11 月 12 日[结束 .NET 6 支持](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core)，建议新部署选用仍受支持的运行时。

| NuGet 包 | 用途 |
| --- | --- |
| GlobalPay.Core | 金额、商户绑定、路由、版本缓存、HTTP 传输和签名工具 |
| GlobalPay.Extensions.DependencyInjection | 可选的 DI 集成，含命名 HTTP 客户端和配置读取作用域 |
| GlobalPay.Providers.Airwallex | PaymentIntent、按商户单号补查、多账户登录、退款、Webhook 订阅、支付方式与银行查询 |
| GlobalPay.Providers.Momo | MoMo v2 支付、退款和 IPN 验签 |
| GlobalPay.Providers.ZaloPay | 建单、回调、退款预校验和结果核对 |

按需引用渠道包，所有 GlobalPay 包使用同一版本。当前为 `2.1.0-preview` 系列。`./eng/Verify-Packages.ps1 -OutputDirectory artifacts/sdk` 会生成唯一版本并导出通过验证的五个包，每次使用新的空目录。CI 还会单独验证只安装 MoMo 包的中英文单商户示例。

## 单商户快速接入

只需直接引用 `GlobalPay.Providers.Momo`，NuGet 会自动引入 Core。先在仓库根目录运行[离线示例](samples/MomoQuickstart)。它使用 .NET 8 和模拟 HTTP，无需密钥，也不会连接支付平台。

```powershell
dotnet run --project samples/MomoQuickstart
dotnet run --project samples/MomoQuickstart
```

首次运行先保存预留，再模拟建单，输出 `CREATE RequiresAction`。第二次启动读取同一份 `attempt.json`，只查原单，输出 `QUERY Succeeded`。后续运行仍只查单。记录在程序输出目录中，只演示单笔订单的核对，不能用于重发，也不能替代生产数据库事务。

**接入自己的应用**时，将下面的代码和[按字段恢复原单](#按字段恢复原单)中的 `SavedPayment` 放入同一文件，或直接复制 [Checkout.cs](samples/MomoQuickstart/Checkout.cs)。启动时调用一次 `Examples.SingleMomo`，从服务端提供密钥、IPN 和回跳地址。示例使用默认商户键与沙箱环境。每次支付先按已授权的订单和尝试号查本地记录，再把结果作为 `existing` 传入 `CheckoutAsync`。

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using GlobalPay;
using GlobalPay.Http;
using GlobalPay.Providers.Momo;

public static partial class Examples
{
    private const bool Sandbox = true;
    private static readonly PaymentProviderKey Key = PaymentProviders.Momo;
    private static readonly PaymentScope Scope = new(PaymentScope.DefaultTenant, Sandbox, new[] { Key });

    // 启动时执行一次，后续复用网关。
    public static IPaymentGateway SingleMomo(Func<string, string> secret, string ipn, string redirect,
        IPaymentHttpTransport? transport = null)
    {
        var builder = new PaymentGatewayBuilder();
        if (transport != null) builder.UseHttpTransport(transport);
        return builder.AddMomo(new MomoOptions
        {
            ProviderKey = Key, UseSandbox = Sandbox, PartnerCode = secret("partner-code"),
            AccessKey = secret("access-key"), SecretKey = secret("secret-key"),
            DefaultIpnUrl = ipn, DefaultRedirectUrl = redirect, RequireCheckoutUrls = true
        }).Build();
    }

    public static async Task<PaymentResult> CheckoutAsync(IPaymentGateway gateway,
        string order, string attempt, Money amount, SavedPayment? existing,
        Func<PaymentSelection, SavedPayment, CancellationToken, Task<bool>> tryReserve,
        CancellationToken ct)
    {
        if (existing != null)
        {
            if (existing.Order != order || existing.Attempt != attempt || existing.OrderId != attempt ||
                existing.Amount != amount.Amount || existing.CurrencyCode != amount.Currency.Code ||
                existing.Digits != amount.Currency.DecimalDigits)
                throw new InvalidOperationException("Attempt does not match this order.");
            return await RecoverAsync(gateway, existing, ct);
        }

        var choice = await gateway.ResolveBindingAsync(Scope, Key, new CreatePaymentRequest
        {
            MerchantOrderId = order, PaymentAttemptId = attempt, Amount = amount,
            ProviderOptions = new MomoPaymentOptions { AutoCapture = true }
        }, ct);
        // 由宿主在同一事务写入唯一尝试、交易条件及查单字段。
        if (!await tryReserve(choice, SavedPayment.BeforeDispatch(choice), ct))
            throw new InvalidOperationException("Load the existing attempt and reconcile it.");
        return await gateway.CreatePaymentAsync(choice, ct);
    }

    public static Task<PaymentResult> RecoverAsync(IPaymentGateway gateway, SavedPayment saved,
        CancellationToken ct)
    {
        var query = saved.Restore();
        if (string.IsNullOrWhiteSpace(query.Payment!.ProviderOrderId))
            throw new InvalidOperationException("Reconcile the original request before querying.");
        return gateway.QueryPaymentAsync(query.Payment.Binding!, query, ct);
    }
}
```

`SavedPayment` 的实现见[按字段恢复原单](#按字段恢复原单)。`tryReserve` 仅在新预留事务提交后返回 `true`。若唯一键冲突，读取已提交的原预留并核对。若出站后超时或取消，保留预留，使用新的取消令牌调用 `RecoverAsync(gateway, saved, ct)`。尚未确认时保持待核对，避免换号重发。确认成功后保存 `Identifiers` 中的成交流水，再按[退款示例](#退款与跨日查询)预留退款额度。

只接一家商户时可跳过下面两种注册方式，直接查看[预留和查单](#选商户预留下单和查单)及[回调](#回调)。

## 一次注册多个 Airwallex

除 `SavedPayment` 外，后续示例共用第二个代码文件，请保留下方的 `using`。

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

下单前由服务端授权具体注册键。超时后用下文的 `FindReservedPaymentAsync` 恢复原 `SavedPayment`。核对本次尝试后将找回的 PaymentIntent ID 补存到 `ProviderOrderId`。

[一把密钥覆盖多个账户](https://www.airwallex.com/docs/developer-tools/api/manage-api-keys)且需要账户级权限时，给每个注册设置独立的 `AirwallexOptions.LoginAsAccountId`。单账户密钥通常留空。各注册独立缓存令牌。分开保存支付登录账户、代收账户 `OnBehalfOfAccountId`、事件账户 `WebhookAccountId` 和订阅管理凭据。切换登录账户要新建注册。支付和订阅管理默认使用同一沙箱地址 `https://api.sandbox.airwallex.com`。

## 数据库商户和混合部署

**数据库里有多少商户，启动时都只需为每种渠道注册一次工厂。** 宿主实现 `IPaymentConfigurationStore`，通过 `AddScoped` 提供实例。以下两种启动方式任选其一。独立构建器传入的 Store 由宿主管理，须支持并发。

```csharp
public static partial class Examples
{
    public static void FromDatabase<TStore>(IServiceCollection services,
        Func<IServiceProvider, TStore> open, Action<PaymentCacheTrace>? cache = null,
        Action<PaymentStoreReadTrace>? reads = null) where TStore : class, IPaymentConfigurationStore
    {
        services.AddScoped(open);
        services.AddGlobalPay()
            .AddAirwallex()
            .AddMomo()
            .AddZaloPay()
            .UseConfigurationStore<TStore>(new PaymentResolverOptions
            {
                // 示例启用 5 分钟缓存。省略此项时每次操作独立读取。
                MetadataLifetime = TimeSpan.FromMinutes(5),
                MaxConcurrentMetadataReads = 16, MaxConcurrentLoads = 16,
                OnCacheResolved = cache, OnStoreReadCompleted = reads,
                LoadTimeout = TimeSpan.FromSeconds(10)
            });
    }

    public static IPaymentGateway Mixed(IPaymentConfigurationStore store, AirwallexOptions hk)
    {
        var binding = new PaymentBinding(new PaymentAddress("tenant-a", hk.UseSandbox, hk.ProviderKey),
            "reg-hk-001", PaymentProviders.Airwallex, hk.ClientId, hk.OnBehalfOfAccountId, hk.LoginAsAccountId);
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

参考 [Airwallex SQLite 实现](samples/Host/SqliteAirwallexStore.cs)和[多进程验证](tests/GlobalPay.UnitTests/MerchantProcessTests.cs)。样例只存版本化密钥引用，默认关闭回调。变更配置时递增版本，事务提交后在各节点调用 `IMerchantCacheInvalidator.Invalidate(address, revision)`。

**停用前先保存原绑定。** `GetRegistrationAsync` 和 `ListRegistrationsAsync` 只返回 `Active` 商户。`Draining` 停止新单、支付方式查询和订阅管理，仍可用原绑定查单、退款、查退、验签和确认或取消已有 MoMo 授权。`Revoked` 禁止继续使用该注册的凭据。

用渠道的 `Describe(options)` 生成描述符。元数据包含生效的产品、限额和回调配置摘要，保留生成描述符所需的非密钥配置，密钥只在 `LoadAsync` 中解析。旧 Store 手写描述符时，请先迁移到 `Describe`。按键预留缺少准备规则时会返回 `MERCHANT_CONFIG_INVALID`。

**缓存时间由调用方配置。** 上面的 DI 示例选择 5 分钟。`MetadataLifetime` 大于零时，同一网关内对同一租户、环境和注册键的并发首次读取或到期刷新共用一次 `GetRevisionAsync`。命中不续期，到期后由下次访问触发刷新。版本没变且实例仍在缓存时，继续使用原实例。目录分页独立读取。若不能接受停用或换密钥延迟，保留默认值 `TimeSpan.Zero`。

默认 `MetadataLifetime = 0`。同一网关按键操作、配置版本稳定且没有重试时，可按下表估算 Store 调用次数。具体 SQL 次数取决于宿主实现。

| 操作 | 元数据读取 | 完整配置加载 |
| --- | ---: | --- |
| MoMo 或 ZaloPay 选择并下单 | 2 | 首次 1，同版本命中 0 |
| 按原绑定查单，或 MoMo 退款 | 1 | 同版本命中 0 |
| ZaloPay 准备并提交退款 | 2 | 同版本命中 0 |

`MaxConcurrentMetadataReads` 限制点查和目录分页，`MaxConcurrentLoads` 单独限制完整读取，每个网关默认各 16。`LoadTimeout` 默认 10 秒，包含排队时间。调用方超时后，忽略取消的底层读取会继续占用名额直到结束。用 `OnStoreReadCompleted` 统计读取类型、是否开始、等待时间、总耗时和错误码。

数据库商户也从原单恢复绑定，避免按当前配置重新路由。立即撤销需同时满足逐次校验和权威读取。显式失效通知会单独保留至多 `MaxEntries` 个地址的版本下限。淘汰商户实例不会清除此记录，历史容量用尽或进程重启后仍须从权威库校验。使用 SQLite 示例的节点用独立稳定的标识调用 `ApplyPendingChanges` 并持续消费到游标不再变化。限时缓存的每个节点都应在配置事务提交后消费失效事件，漏收时可能用旧值直至到期。参见[部署验收](docs/dynamic-multi-merchant.md#部署与失效验收)。

### 缓存与聚合诊断

`MaxEntries` 默认 1,024，统计单个网关内不同的租户、环境、注册键组合。按地址独立加锁，满载时先在最多 8 个候选中淘汰较久未用的空闲项，必要时再扫描。正在使用、刷新或加载的条目受保护。`IdleLifetime` 默认 15 分钟，由访问触发清理。淘汰后同版本实例也可能重建。

[并发方案与实测数据](docs/benchmarks/README.md)比较全局锁、商户独立锁、64 分片和主线。16 并发、256 家均匀热命中时，主线约为每秒 2,907 万次本地操作。加入模拟 HTTP 等待后，各版每秒约完成 1,016～1,021 次模拟下单。热命中场景显式缓存 5 分钟，生产选型应优先核对停用时限、工作集和存储延迟。

| 观测 | 建议处理 |
| --- | --- |
| `OnCacheResolved` 的 `MetadataHit`、`ProviderHit`、`MetadataJoined`、`LoadJoined` | 分开统计命中和合并等待。外部解析结束后回调一次。只读取元数据时不统计实例命中率 |
| `Entries`、`IdleEvictions`、`CapacityEvictions`、`CapacityRejected` | 容量用尽且所有条目被占用时，仍抛出 `MERCHANT_STORE_UNAVAILABLE`。用 `CapacityRejected` 区分容量问题与 Store 故障 |
| `Attempts`、`Elapsed`、`ErrorCode` | 跟踪版本重试和解析 p95、p99。解析耗时不含支付 HTTP。用 `OnStoreReadCompleted` 统计实际读取及排队。两个回调都应快速返回且能并发执行 |

`GetPaymentMethodsReportAsync` 的 `PrefilteredCount` 统计已授权且启用的商户中，环境或固定币种明确不匹配的数量。目录分页、授权和版本失效仍执行。MoMo 和 ZaloPay 声明固定币种。第三方渠道仅在所有产品和版本均满足同一币种限制时设置 `HasFixedPaymentCurrencies`。动态产品仍查询渠道。聚合与按绑定查询均拒绝金额和币种冲突。自动路由无匹配时返回 `PAYMENT_ROUTE_NOT_FOUND`，存在歧义时返回 `PAYMENT_ROUTE_AMBIGUOUS`。

## 查询商户可用的渠道能力

订单页使用服务端授权后从原单还原的绑定。新收银台可从授权范围内的活跃注册取得绑定。[GetCapabilitiesAsync](src/GlobalPay.Core/Gateway/PaymentCapabilities.cs) 只读注册元数据，返回原绑定、配置版本、商户状态和当前网关可用的操作，不加载密钥，也不请求渠道。

```csharp
public static partial class Examples
{
    public static async Task<bool> ShowRefundActionAsync(IPaymentGateway gateway,
        PaymentBinding saved, CancellationToken ct)
    {
        var capabilities = await gateway.GetCapabilitiesAsync(saved, ct);
        return capabilities.Supports(PaymentCapability.PrepareRefund |
            PaymentCapability.Refund | PaymentCapability.QueryRefund);
    }
}
```

`Supports` 要求传入的标志全部可用，传入 `None` 返回 `false`。示例只决定是否展示退款入口。真正退款时，宿主仍要鉴权、核对原单并占用可退额度，SDK 会再次检查绑定和操作条件。某个标志可用，不能证明远端已开通权限或某笔订单符合条件。

| 注册 | 影响可用操作的条件 |
| --- | --- |
| Airwallex | 支付、支付与退款通知验签、订阅管理可分别配置。管理能力需要独立凭据并启用 `AddAirwallexWebhookManagement()` |
| MoMo | `ConfirmPayment` 包括确认和取消。生产环境需要共享的 `IMomoConfirmationStore`，实际调用还需已核验的授权凭据 |
| ZaloPay | 生成订单号要求注册活跃。停接新单后仍可生成退款号并校验退款。统一退款准备独立于原有渠道专用扩展 |

`Draining` 允许按原绑定处理历史交易。`Revoked` 返回 `MERCHANT_DISABLED`。查询沿用原来的元数据有效期和失效机制。各节点需按当前配置重建描述，外部配置库和自定义网关详见[能力矩阵](docs/dynamic-multi-merchant.md#按原绑定发现渠道能力)与[迁移步骤](MIGRATION.md#接入渠道能力发现)。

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
        var choice = await gateway.ResolveBindingAsync(scope, authorizedKey, request, ct);
        if (!await tryReserve(choice, ct))
            throw new InvalidOperationException("Reconcile the existing payment attempt.");
        return await gateway.CreatePaymentAsync(choice, ct);
    }

    public static Task<PaymentResult?> FindReservedPaymentAsync(
        IPaymentGateway gateway, SavedPayment saved, CancellationToken ct)
    {
        var query = saved.Restore();
        return gateway.FindPaymentAsync(query.Payment!.Binding!, query, ct);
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

`choice.Request` 已包含有效产品和可提前确定的渠道编号，包括 ZaloPay 的 `app_trans_id`。将 `SelectedRoute` 的条件和 `SelectionFingerprint` 与预留一起保存。指纹仅用于对比交易条件，授权始终由服务端完成。发送前会复核商户、产品、金额、标识和配置端点。只轮换密钥可继续提交。原产品停用或端点变更时，处理 `PAYMENT_ROUTE_CHANGED`，不要改号重付。

默认传输的 `PaymentHttpOptions.Timeout` 为 30 秒，覆盖读取正文。若传入的 `HttpClient.Timeout` 更短，以较短者为准。成功和错误响应都按处理器解压后交给 SDK 的字节计数，限制取 `MaxResponseBytes`（默认 1 MiB）与客户端 `MaxResponseContentBufferSize` 中较小值。超限返回 `RESPONSE_TOO_LARGE`，不保留正文。出站后超时或超限都要先核对原单。

### 预留时要存什么

`SavedPayment.BeforeDispatch(choice)` 用于后续查单。若还需要在确认未出站时恢复提交，必须另存原绑定、修订、请求字段、完整路由与不透明指纹。仅保存摘要无法还原原值。

| 渠道 | 从准备后的 `choice.Request` 额外保留 |
| --- | --- |
| MoMo | `((MomoPaymentOptions)r.ProviderOptions!).AutoCapture`。手动扣款保留 `false`，另存原 `ExtraData` |
| ZaloPay | `r.ReturnUrl` 已包含嵌入的有效回跳地址。另存 `(r.ProviderOptions as ZaloPayPaymentOptions)?.BankCode`、所需扩展字段、实际 `app_user` 和 `app_trans_id` |
| Airwallex | 原登录账户、代收账户、稳定请求号、`CustomerId` 和产品，成功建单后补存 PaymentIntent ID |

表中 `r` 指准备后的请求。恢复前确认是否已经出站。提交未发送的预留时，保留完整 `PaymentSelection`。Airwallex 非 `null` 的 `CustomerId`、MoMo 非空 `ExtraData` 和 ZaloPay 的实际用户需要新版指纹。旧记录无法证明这些内容时，暂停提交，按[迁移指南](MIGRATION.md)核对。切勿删指纹重发。非空白 `Description`、非空 `Metadata`、Airwallex 的 `StatementDescriptor` 和 ZaloPay 自定义订单明细会启用 v4 指纹。指定支付登录账户时使用 v5，仍覆盖这些字段。原样保存这些值，元数据键的插入顺序可以变化。日志只记录允许的字段，切勿展开请求对象。

**原单查询。** MoMo、ZaloPay 的 `Payment.PaymentAttemptId` 一旦提供，须在 `Payment.ProviderOrderId` 或顶层 `ProviderOrderId` 提供原渠道订单号，同时提供时必须一致。缺号会在 HTTP 前抛出 `ArgumentException`。旧标量入口保留业务号回退。

**渠道恢复。**

- Airwallex 返回成功、取消或失败时不再提供支付动作。收到 401 只失效本次使用的令牌，后续调用重新登录，原请求不会自动重发。[认证错误说明](https://www.airwallex.com/docs/api/errors)
- Airwallex 缺少意图 ID 时，`FindPaymentAsync` [按商户单号补查](src/GlobalPay.Providers.Airwallex/AirwallexPaymentLookup.cs)。多条或有下一页报 `AIRWALLEX_PAYMENT_AMBIGUOUS`。标识冲突、原请求号缺少渠道佐证或分页异常报 `INVALID_RESPONSE`。两种情况均暂停自动确认。
- MoMo 快速示例开启 `RequireCheckoutUrls`，检查订单和配置合并后的通知与跳转地址是否齐全。默认关闭以兼容旧接入，外部注册的受信任通知地址要求始终有效。`Authorized` 不触发履约。手动扣款由宿主按签约产品完成确认或取消。
- ZaloPay 按[越南当日](https://docs.zalopay.vn/docs/specs/order-create/)校验新单。测试可注入 `UtcNow`。`ExplicitAppTimeMs` 不能把昨日订单当成今日新单。

### 建单中断后统一补查

导入 `GlobalPay`，从服务端预留记录还原原绑定和 `QueryPaymentRequest`。三个渠道统一调用 `gateway.FindPaymentAsync(binding, query, ct)`。已有的 `QueryPaymentAsync` 保持原查单语义。两个入口都支持原 `Active` 或 `Draining` 绑定，`Revoked` 拒绝。

使用过早期预览版 Airwallex 专用补查的项目，请改用 `FindPaymentAsync` 并重新编译。只转发 `ExecuteAsync` 的自定义网关还需转发 `IPaymentLookupGateway`。详见[迁移指南](MIGRATION.md#接入三渠道统一补查)和[公开 API 审查与对比图](docs/public-api-review.md)。

| 渠道 | 查询依据 | 未找到时的行为 |
| --- | --- | --- |
| Airwallex | 有意图 ID 直接查询。缺少时按原账户和商户订单号搜索，并核对已保存的请求号 | 仅完整空页返回 `null`。按 ID 查询失败不会触发列表搜索 |
| MoMo | 原 `orderId`，保存在 `ProviderOrderId` | [错误码 42](https://developers.momo.vn/v3/docs/payment/api/result-handling/resultcode/) 也可能表示编号无效，保留原错误 |
| ZaloPay | 原 `app_trans_id`，跨日保留原越南日期前缀 | [返回码 2、子码 -101](https://docs.zalopay.vn/docs/developer-tools/knowledge-base/status-codes/) 且没有处理中、非零金额或交易号等冲突证据时返回 `null` |

MoMo 和 ZaloPay 仅传 `MerchantOrderId` 时，它必须恰好是原来发给渠道的订单编号。只要传入 `Payment` 或旧交易引用，就必须同时提供原 `ProviderOrderId`。不能从请求号、成交流水或今天的日期重建。

`null` 仅表示本次没有匹配记录。`Pending` 是已返回的交易状态。超时、取消、拒绝请求和结果不唯一分别处理。保留原预留，禁止自动重建，入账前核对标识、金额及业务归属。自定义网关和渠道需实现[可选补查能力](src/GlobalPay.Core/Gateway/PaymentLookup.cs)，缺失时报 `UNSUPPORTED_OPERATION`。

### 按字段恢复原单

以下示例将已关联业务订单的 `PaymentIdentifiers` 和原单金额保存为标量。重启后三个渠道均可使用上文的 `FindReservedPaymentAsync`。MoMo 快速示例中的 `RecoverAsync` 用于已知原订单号的查单。保留原预留，后续查单或回调缺少某个编号时不要用空值覆盖它。退款同样保存 `RefundIdentifiers`。避免整体序列化 SDK 对象，日志只记录允许的字段。

```csharp
public sealed record SavedPayment(
    string Tenant, bool Sandbox, string Key, string Registration, string Channel,
    string Merchant, string? Account, string Order, string? Attempt, string? Product,
    string? OrderId, string? RequestId, string? TransactionId, decimal Amount, string CurrencyCode, int Digits,
    string? LoginAsAccountId = null)
{
    public static SavedPayment BeforeDispatch(PaymentSelection choice)
    {
        var b = choice.Binding;
        var r = choice.Request;
        return Save(new PaymentIdentifiers
        {
            Binding = b, ProviderKey = b.ProviderKey, AccountId = b.AccountId,
            MerchantOrderId = r.MerchantOrderId, PaymentAttemptId = r.PaymentAttemptId,
            PaymentMethodCode = r.PaymentMethodCode, ProviderOrderId = r.ProviderOrderId,
            ProviderRequestId = r.ProviderRequestId
        }, r.Amount);
    }

    public static SavedPayment Save(PaymentIdentifiers ids, Money expected)
    {
        var b = ids.Binding ?? throw new InvalidOperationException("Missing payment binding.");
        return new SavedPayment(b.Address.TenantId, b.Address.UseSandbox, b.ProviderKey.Value,
            b.RegistrationId, b.ChannelKey.Value, b.MerchantId, b.AccountId,
            ids.MerchantOrderId ?? throw new InvalidOperationException("Missing order."),
            ids.PaymentAttemptId, ids.PaymentMethodCode, ids.ProviderOrderId, ids.ProviderRequestId,
            ids.ProviderTransactionId, expected.Amount, expected.Currency.Code, expected.Currency.DecimalDigits,
            b.LoginAsAccountId);
    }

    public QueryPaymentRequest Restore()
    {
        var address = new PaymentAddress(Tenant, Sandbox, new PaymentProviderKey(Key));
        var b = new PaymentBinding(address, Registration, new PaymentProviderKey(Channel), Merchant, Account, LoginAsAccountId);
        return new QueryPaymentRequest
        {
            MerchantOrderId = Order, ExpectedAmount = Money.FromMajorExact(Amount, new Currency(CurrencyCode, Digits)),
            Payment = new PaymentIdentifiers
            {
                Binding = b, ProviderKey = b.ProviderKey, AccountId = Account,
                MerchantOrderId = Order, PaymentAttemptId = Attempt, PaymentMethodCode = Product,
                ProviderOrderId = OrderId, ProviderRequestId = RequestId, ProviderTransactionId = TransactionId
            }
        };
    }
}
```

## 实扣金额与授权确认

Airwallex 建单、查单和验签后的支付通知用 `Amount` 表示订单金额，用 `CapturedAmount` 表示实扣金额。例如订单 100 欧元、实扣 80 欧元时，`RawStatusCode` 保留 `SUCCEEDED`，统一状态为 `Pending`。只有成功且足额扣款才返回 `Succeeded`。实扣为零、缺失或与订单金额不符时，保留预留并沿原绑定核对，暂停履约。不能仅因状态待核对而再次扣款。

建单、两种查单和已验签支付通知分别读取 `PaymentResult.Metadata` 或 `PaymentNotification.Payment.Metadata`。只读快照仅含渠道实际返回的内容，缺失为 `null`，空对象保留为空，默认 System.Text.Json 输出会忽略这些字段。入账前核对业务类型、单号和原归属，查单与通知共用事务去重。[列表接口](https://www.airwallex.com/docs/api/payments/payment_intents/list)的请求号对应最近一次操作，无法证明是原支付尝试时暂停自动确认。详见[补查和重启恢复](docs/airwallex-recovery.md)。

MoMo 的 `captureWallet` 和 `payWithCC` 支持 `AutoCapture = false`。查单时传入保存的 `PaymentIdentifiers`（含 `Binding` 和原渠道订单号）及 `ExpectedAmount`。确认要求查单结果为 `Authorized`（`9000`）且带有渠道生成的 `PaymentResult.Authorization`。即使建单请求号是纯数字，也不能用它扣款或取消。

在构建网关或生成配置快照前设置 `options.ConfirmationStore = store`。生产环境手动确认必须提供共享的 `IMomoConfirmationStore`，缺失时返回 `MOMO_CONFIRMATION_STORE_REQUIRED`。沙箱未配置时仅在当前 Provider 实例内保存最多 4,096 笔，跨进程或重启测试也要配置共享存储。参见[单机 SQLite 示例](samples/Host/SqliteMomoConfirmationStore.cs)和[迁移步骤](MIGRATION.md#升级-momo-手动确认)。

保存原单字段和决策记录。`Authorization` 是进程内凭据，重启后需要重新查单。IPN 或自行拼装的结果不能替代该凭据。

把原查单结果、决策（`Capture` 扣款或 `Cancel` 取消）和独立请求号传给 `ConfirmMomoPaymentAsync`。SDK 在发送前调用 `TryReserveAsync`。重复或冲突时返回 `MOMO_CONFIRMATION_RESERVED`，应读取原记录。重启、超时或结果不明时按原单查询，示例提供 `Find` 和 `ReconcileAsync`。查到仍是授权时继续等待核对，不会自动补发。只有扣款成功才能确认成交。

```csharp
public static partial class Examples
{
    public static Task<PaymentResult> ConfirmHoldAsync(IPaymentGateway gateway, PaymentBinding saved,
        PaymentResult authorized, MomoConfirmationAction action, string reservedId, CancellationToken ct) =>
        gateway.ConfirmMomoPaymentAsync(saved, new MomoConfirmationRequest
        {
            Authorization = authorized, Action = action, RequestId = reservedId
        }, ct);
}
```

## 退款与跨日查询

**兼容边界**　MoMo、ZaloPay 查单依赖渠道订单号。单独设置顶层 `ProviderTransactionId` 不校验响应流水。已有确认流水时传 `Payment.ProviderTransactionId` 和 `ExpectedAmount`。旧退款入口在 `Payment` 缺失时会把数字旧值当成成交流水，请先核实来源。新接入始终传原单的 `PaymentIdentifiers`，禁止把请求号或客户端令牌用作退款流水。

Airwallex、MoMo 和 ZaloPay 统一使用 [PrepareRefundAsync](src/GlobalPay.Core/Gateway/RefundPreparation.cs)。先查已有预留并核对原支付。准备阶段读取原商户配置、校验请求，返回带 `Binding` 和 `ProviderRefundRequestId` 的新请求。它不发起渠道请求，也不占用余额。旧的 `PrepareZaloPayRefundAsync` 和现有提交、查退方法继续可用。

示例中的 `tryReserve` 在同一事务里校验原付款币种、按原商户和业务退款号去重、检查并占用可退余额、保存请求号和付款标识。只有首次成功提交预留事务的调用方才能发送。提交超时或取消后保留占用，使用独立取消令牌查退，禁止自动重发。详见[退款流程与重启恢复](docs/refund-recovery.md)。

Airwallex 和 MoMo 按 `ProviderRefundRequestId ?? IdempotencyKey ?? MerchantRefundId` 取退款请求号。ZaloPay 缺少前两项时生成含越南日期和应用号的退款编号。已有编号不重新生成。MoMo 预留前检查最终值满足[渠道 50 字符上限](https://developers.momo.vn/v3/docs/payment/api/payment-api/refund/)，SDK 当前不检查该长度。保存 `RefundResult.Identifiers` 供查退使用。旧顶层 `ProviderRefundId` 可能是占位值 `"0"`，此时结构化字段为 `null`，不要把占位值传给查询。

```csharp
public static partial class Examples
{
    public static async Task<RefundResult> RefundAsync(IPaymentGateway gateway, PaymentBinding saved,
        string order, PaymentIdentifiers paid, string refund, Money amount,
        Func<RefundRequest, CancellationToken, Task<bool>> tryReserve, CancellationToken ct)
    {
        var request = await gateway.PrepareRefundAsync(saved, new RefundRequest
        {
            MerchantOrderId = order, MerchantRefundId = refund,
            Payment = paid, RefundAmount = amount
        }, ct);
        if (!await tryReserve(request, ct))
            throw new InvalidOperationException("Reconcile the existing refund.");
        return await gateway.RefundAsync(saved, request, ct);
    }

    public static IRefundConflictEvidence? ReadRefundConflict(PaymentProtocolException error) =>
        error.InnerException as IRefundConflictEvidence;
}
```

**查退超时和退款冲突要分开处理。** SDK 的 [RefundStatus](src/GlobalPay.Core/Models/PaymentEnumsAndActions.cs) 只有 `Pending`、`Succeeded`、`Failed`。查退超时保留原状态。`Review`（待复核）是业务系统持久化的标记。收到与已保存终态相反的结果时，即使调用没有抛异常，宿主也应暂停该支付尝试的新退款。

提交或查退抛出 `PaymentProtocolException` 时，可用上面的 `ReadRefundConflict` 读取 [IRefundConflictEvidence](src/GlobalPay.Core/Models/TransactionIdentifiers.cs)。例如原流水为 `100`，渠道却返回流水 `101` 和成功状态。保留原流水和额度，单独记录观测值。即使没有冲突明细，也不能据此判定失败或换号重发。详见[重复请求、超时和冲突处理表](docs/refund-recovery.md#如何区分重复请求超时和退款冲突)。

三个渠道均可传入原付款标识和预留的**退款金额**。渠道返回金额时 SDK 会核对。Airwallex 需要退款响应中的 `ProviderRefundId`，超时未取得该编号时应通过验签后的退款通知或商户后台核对。MoMo 按商户退款号查找 `refundTrans` 中对应的明细，查询成功却没有匹配项时仍为 `Pending`。

```csharp
public static partial class Examples
{
    public static Task<RefundQueryResult> ReconcileRefundAsync(IPaymentGateway gateway,
        RefundIdentifiers refund, Money reserved, CancellationToken ct)
    {
        var binding = refund.Binding ?? throw new InvalidOperationException("Restore the original binding.");
        var paid = refund.Payment ?? throw new InvalidOperationException("Restore the original payment.");
        return gateway.QueryRefundAsync(binding, new QueryRefundRequest
        {
            Binding = binding, Payment = paid, ExpectedAmount = reserved,
            MerchantRefundId = refund.MerchantRefundId, ProviderRefundRequestId = refund.ProviderRefundRequestId,
            ProviderRefundId = refund.ProviderRefundId
        }, ct);
    }
}
```

Airwallex 创建和查询退款时均核对付款意图、金额和币种。渠道回传的请求号、商户退款号、商户订单号和关联账户必须与原记录一致。允许省略元数据，查询响应仍须有匹配的请求号或商户退款号。

Airwallex 退款通知的 `AccountId` 保留外层事件账户。退款和支付意图对象返回的 `connected_account_id` 必须匹配原代收账户。若事件账户和代收账户不同，支付通知必须提供匹配的 `connected_account_id`，退款通知也可用对象内的 `account_id` 核对。归属不明时会抛出 `PaymentProtocolException`。请保留预留记录，按原绑定查单或查退。详见[账户核对规则](docs/webhook-architecture.md#airwallex-支付与退款账户核对)。

MoMo 提交退款和查询匹配明细时，金额为零、负数或与预留不符都会触发 `PaymentProtocolException`。`InnerException` 中的 `MomoRefundConflictException` 仅供对账。失败或待处理时允许金额缺失或为 `null`。确认成功须有正金额及有效退款流水。

ZaloPay 受理后保持 `Pending`，跨越越南当地零点仍使用原 `m_refund_id` 查询。未确认的结果保留额度。金额缺失或为 `null` 时，`ConfirmedAmount` 为 `null`。金额非正或与 `ExpectedAmount` 不符时抛出 `PaymentProtocolException`。参见 [SQLite 宿主的预留、重启恢复、去重和历史分区迁移](samples/Host/ZaloPayHost.cs)。

SQLite 示例会保留成功、失败或过期状态，迟到的待处理结果无法重新打开付款入口。经验证的成功可以确认原交易。同一订单有两次成功时，第二笔记录在 `duplicate_payments` 供宿主核对，履约发件箱仅保留一条记录。同一分区的两次尝试共用一个成交流水时，第二次会写入 `settlement_conflicts` 供复核，不会触发履约。升级示例数据库前先排查历史冲突。

[SQLite 示例的待复核流程](docs/refund-recovery.md#宿主怎样保留待复核记录)在同一事务中保存首次冲突并标记 `Review`，提交后抛出 `InvalidOperationException`。重启或再次查退均不会自动解除标记。已发出的其他退款仍需逐笔对账。

每次查询单独登记在 `refund_checks`。相关查询未结束时，不能再用失败退款释放的额度补退。若进程在查询期间意外退出，请先[复核中断的查询](MIGRATION.md)再清理对应记录。

## 回调

调用方保留自己的 HTTP 入口，确定回调对应的商户并负责可靠接收。多商户接入可参考 [Webhook 架构与调用示例](docs/webhook-architecture.md)和[渠道差异与兼容性评审](docs/webhook-compatibility-review.md)。

用服务端保存的端点映射确定唯一绑定，传入原始请求字节和请求头。Airwallex 固定商户和外部商户启用验签时都需要订阅密钥、预期账户（`WebhookAccountId` 或 `OnBehalfOfAccountId`）和正的 `WebhookTimestampTolerance`。提供密钥会默认启用验签，除非显式指定 `EnableWebhooks = false`。MoMo 和 ZaloPay 外部商户建单前需在配置中固定 HTTPS 通知地址。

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

验签后仍须核对原单、收款主体、金额与币种。以租户、环境、注册 ID 和事件 ID 去重，另以业务订单约束履约次数。退款通知按原退款预留核对部分退款金额。应在一个事务中更新状态并写入相应任务。未知事件留作审计。

### 向支付平台应答

调用方确认已可靠接收或已处理同一事件后再返回成功。支付事件的 `RecommendedAckStatusCode` 和 `RecommendedAckBody` 提供应答建议，SDK 不写入 HTTP 响应。

| 渠道 | 成功收到通知时的应答 |
| --- | --- |
| Airwallex | HTTP 200。退款和已留档的未知事件也由调用方应答 |
| MoMo | HTTP 204，空正文 |
| ZaloPay | HTTP 200，JSON 中 `return_code` 为 `1` |

### Airwallex 订阅管理（按需启用）

已有订阅时可直接验签。只有授权管理服务需要启用以下操作。用独立的 [Scoped API Key](https://www.airwallex.com/docs/developer-tools/api/manage-api-keys) 构造 `new AirwallexWebhookCredentials(clientId, apiKey, loginAsAccountId)`。第三个参数可省略，指定时只用于管理登录的 `x-login-as`。该密钥需拥有 [Webhook 读写及相应事件权限](https://www.airwallex.com/docs/api/webhooks/webhooks)。支付密钥、管理密钥、订阅验签密钥各自独立。

```csharp
public static partial class Examples
{
    public static void RegisterAdmin(IServiceCollection services, PaymentBinding binding,
        AirwallexWebhookCredentials credentials)
    {
        var options = new AirwallexOptions
        {
            ProviderKey = binding.ProviderKey, UseSandbox = binding.Address.UseSandbox,
            OnBehalfOfAccountId = binding.AccountId, WebhookManagement = credentials
        };
        services.AddGlobalPay().AddAirwallex(binding, options).AddAirwallexWebhookManagement();
    }

    public static Task<AirwallexWebhook> CreateSubscriptionAsync(IPaymentGateway gateway,
        PaymentBinding binding, string savedRequestId, string approvedUrl, CancellationToken ct)
    {
        return gateway.CreateAirwallexWebhookAsync(binding, new AirwallexCreateWebhookRequest
        {
            RequestId = savedRequestId,
            Url = approvedUrl,
            Version = "2022-11-11",
            Events = new[] { "payment_intent.succeeded", "refund.settled" }
        }, ct);
    }
}
```

独立管理服务可以省略支付 `ApiKey`。独立验签服务也可省略支付凭据，只配置原绑定、`EnableWebhooks = true`、签名密钥、期望账户和正数时间容差。以下示例从显式绑定取得身份。简写注册仍需 `ClientId`。这两类注册均不参与支付路由。

固定配置和数据库配置都使用 `Active` 绑定。动态商户在管理服务的配置快照中设置 `WebhookManagement`，并在现有 `AddAirwallex()` 后调用一次 `AddAirwallexWebhookManagement()`。独立构建器和 DI 使用相同的扩展。请验证调用者有权操作对应的远程订阅，并审核 HTTPS 地址。SDK 不会在启动、支付或验签时注册订阅。

- 创建前保存稳定的请求号（最多 50 个字符），按账户支持的版本和事件填写参数。超时后先核对结果，避免使用新请求号重复创建。
- 保存 `Id`。使用 `GetSigningSecret()` 显式读取平台返回的密钥并安全保存。配置接收端的 `WebhookSecret`、预期账户与时间容差。SDK 不会自动切换验签密钥。
- `GetAirwallexWebhookAsync` 读取单条。`ListAirwallexWebhooksAsync` 每次只取一页，下一次将 `PageAfter` 或 `PageBefore` 传给 `page` 参数。
- `UpdateAirwallexWebhookUrlAsync` 只能修改 URL。`DeleteAirwallexWebhookAsync` 返回平台的 `deleted` 布尔值。事件集合及载荷版本的更换由调用方安排。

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

有外部配置时，未指定商户的自动路由、枚举和跨商户聚合都需要 `IPaymentRegistrationDirectory`，缺少时返回 `MERCHANT_DIRECTORY_REQUIRED`。默认每页 100 条，授权范围最多 1,000 个候选（含非活跃记录）。报告模式每批最多并发查询 4 家，严格模式逐家查询。两者默认最多聚合 10,000 项。

`Any` 自动路由会在排序前检查 MoMo 默认产品的金额限制。Airwallex 未配置 `CheckoutMethodCodes` 时，静态目录仅列出卡，未指定产品的收银台可保留开放选择。配置白名单后，唯一匹配项会写入预留，多项匹配时请明确指定产品代码。客户端按 `NextAction.PaymentMethodCode` 限制收银台选项。实时返回的 `RequiresExplicitProvider` 产品需指定注册键和产品代码，提交前会再查有效性。显式白名单仍生效。建单传 `NotifyUrl` 将在登录前被拒绝。MoMo 请求错误（如 `10`、`42`）通过 `GlobalPayException.ProviderErrorCode` 返回，`40`、`41`、`43` 及未知结果需保留原单核对。

## 在 Windows x64 上验证

使用带完整历史的 Git 仓库，安装 .NET 10 SDK、.NET 8 运行时和 Visual Studio C++ 桌面开发工具。在根目录用 PowerShell 7 执行以下命令。.NET 6 兼容性验证采用自包含发布，无需全局安装旧运行时。

```powershell
dotnet restore GlobalPay.sln --force-evaluate -p:NuGetAudit=true -p:NuGetAuditMode=all -p:NuGetAuditLevel=low -warnaserror
dotnet build GlobalPay.sln -c Release
dotnet test tests/GlobalPay.UnitTests/GlobalPay.UnitTests.csproj -c Release
./eng/Verify-Readme.ps1
$feed = "artifacts/sdk-$([guid]::NewGuid().ToString('N'))"
./eng/Verify-Packages.ps1 -OutputDirectory $feed
./eng/Verify-PackageRuntimes.ps1 -PackageSource $feed
$smoke = "tests/GlobalPay.AotSmokeTest/GlobalPay.AotSmokeTest.csproj"
dotnet run --project $smoke -c Release
dotnet publish $smoke -c Release -r win-x64 --self-contained false
& ./tests/GlobalPay.AotSmokeTest/bin/Release/net8.0/win-x64/publish/GlobalPay.AotSmokeTest.exe
dotnet publish $smoke -c Release -r win-x64 --self-contained true -p:SmokePublishMode=Trimmed -o artifacts/smoke/trim
& ./artifacts/smoke/trim/GlobalPay.AotSmokeTest.exe
dotnet publish $smoke -c Release -r win-x64 --self-contained true -p:SmokePublishMode=NativeAot -o artifacts/smoke/aot
& ./artifacts/smoke/aot/GlobalPay.AotSmokeTest.exe
```

[工程规范](AGENTS.md)说明了依赖和 AOT 要求。离线验证使用模拟渠道，正式切流前仍需逐商户完成沙箱交易、回调和回滚演练。
