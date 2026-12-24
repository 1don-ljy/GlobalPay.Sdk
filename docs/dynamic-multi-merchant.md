# GlobalPay.Sdk 2.1 预览版 | 统一支付网关与动态多商户

**本仓库已实现单网关架构。** 业务系统只注入 `IPaymentGateway`。固定配置、数据库和配置中心共用商户绑定、路由、实例解析和渠道执行流程。商户配置来源由应用启动时配置，业务代码按订单绑定调用。

本文描述 2.1 预览版。1.x 到 2.0 的破坏性变化见[架构影响评审](payment-gateway-v2-impact.md)。已运行 2.0 或早期预览版的应用请先读[迁移指南](../MIGRATION.md)。性能决策与逐轮数据见[缓存并发比较](benchmarks/README.md)。离线验证包含本地构建、数据库样例与模拟渠道。实际商户沙箱验收及切流由部署方执行。

| 最重要的判断 | 结论 |
| --- | --- |
| 业务复杂度 | 同一笔订单只有一套支付、查询、退款和通知入口。配置从文件迁到数据库不改变该订单的操作方式 |
| 现有架构影响 | **核心分派、公共接口与路由变化大**。五包依赖方向、三个目标框架、金额模型、HTTP 连接池和渠道协议保留 |
| 升级代价 | 仅替换 DLL 无法保证旧程序运行。使用同步枚举、直接持有 Provider 或自定义路由的项目需要明确迁移 |
| 上线前验证 | 按租户和注册逐步验证商户沙箱、回调映射、历史订单恢复及回滚，期间同一支付尝试只有一个写入方 |

## 1. 为什么只保留一个网关

以同一个香港商户为例。最初随应用发布配置，后来改由数据库管理。迁移当天仍会收到旧订单的回调与退款请求。若调用方必须判断该用哪个网关，配置迁移就会影响订单处理。用稳定的 `PaymentBinding` 记录收款主体与渠道注册，迁移只改变查找配置的位置。

| 方案 | 调用方需要知道什么 | 运行时限制 | 评审 |
| --- | --- | --- | --- |
| 启动时循环注册 | 商户键 | 变更需重建注册集合，适合能随发布换配置的应用 | 保留为固定配置方式 |
| 两个对等业务网关 | 商户键、来源、调用哪个网关 | 两套入口都要维护退款、通知、查询、路由与渠道扩展 | 放弃此前 `IMerchantPaymentGateway` 方案 |
| 单网关保留所有同步语义 | 商户键 | 同步枚举无法自然表达远程分页，缓存命中集合会随访问顺序变化，直接返回 Provider 无法收回引用 | 不作为长期契约 |
| **单网关与异步解析** | 已授权的商户范围、持久化的交易绑定 | 配置读取会失败，需处理版本、缓存、停用和租户隔离 | **采用，按主版本管理兼容性** |

## 2. 调用方体验

### 固定与外部商户如何注册

两个稳定的 Airwallex 商户可以使用两个不同的 `ProviderKey`，直接调用 `services.AddGlobalPay().AddAirwallex(hkOptions).AddAirwallex(sgOptions)`。简写注册使用租户 `default`，以标准化的注册键作为 `RegistrationId`。显式绑定重载适合多租户、已有注册 ID 或需要声明状态的情况。凭据由宿主提供。

商户配置在数据库中且需要随时增删时，按渠道注册工厂。下面的 `open` 是宿主创建 Store 的工厂，返回的对象由 DI 作用域管理。

```csharp
using System;
using GlobalPay;
using GlobalPay.DependencyInjection;
using GlobalPay.Providers.Airwallex;
using GlobalPay.Providers.Momo;
using GlobalPay.Providers.ZaloPay;
using Microsoft.Extensions.DependencyInjection;

public static class MerchantSetup
{
    public static void Configure<TStore>(IServiceCollection services,
        Func<IServiceProvider, TStore> open) where TStore : class, IPaymentConfigurationStore
    {
        services.AddScoped(open);
        services.AddGlobalPay()
            .AddAirwallex()
            .AddMomo()
            .AddZaloPay()
            .UseConfigurationStore<TStore>();
    }
}
```

- 带 Options 的注册声明固定商户。无参注册启用从外部配置创建 Provider 的能力。混合时可链式调用 `.AddAirwallex(binding, hkOptions).AddAirwallex().UseConfigurationStore<TStore>()`，同一内置渠道工厂只保留一份。
- 单例网关通过独立作用域获取 Store。独立构建器调用 `UseConfigurationStore(store)`，由宿主管理线程安全的实例。两种方式共用一个 Core 实现。
- 构建时拒绝缺失渠道工厂或缺失 Store 的单边配置。启动时显式运行 `ValidateConfigurationAsync`，混合配置逐一检查固定地址是否冲突。该检查不枚举外部商户，也不验证所有商户的凭据可用性。首次业务操作也会执行尚未完成的检查。
- 数据库实现参考 [SqliteAirwallexStore](../samples/Host/SqliteAirwallexStore.cs)，演示身份约束、条件更新、密钥引用、同事务变更记录、一致分页和按节点消费。该样例只接入 Airwallex 支付 API。宿主负责接入密钥库和定时消费变更。

### 业务调用顺序

[中文接入示例](../README.zh-CN.md)和[英文接入示例](../README.md)包含可编译代码。以下片段说明与宿主订单服务的协作顺序，`orders` 由应用实现。`scope` 来自服务端授权，`request` 已包含稳定尝试号与该渠道所需的请求号。ZaloPay 的 `app_trans_id` 由渠道在选择时直接生成并校验。

```csharp
// 支付服务只注入一个 IPaymentGateway gateway。
var saved = await orders.FindAuthorizedAttemptAsync(scope, request, ct);
if (saved != null)
    return await orders.ReconcileAsync(saved, ct);

var selection = await gateway.ResolveBindingAsync(scope, authorizedKey, request, ct);

// 唯一约束保证同一次尝试只预留一次，提交事务后才调用渠道。
var attempt = await orders.ReserveAsync(scope, selection, ct);
if (!attempt.IsNew)
    return await orders.ReconcileAsync(attempt, ct);

return await gateway.CreatePaymentAsync(selection, ct);
```

```csharp
// 查单、退款分别从经过授权的原交易记录恢复绑定。
var payment = await gateway.QueryPaymentAsync(order.Binding, query, ct);
var refund = await gateway.RefundAsync(order.Binding, reservedRefund, ct);

// 回调入口由服务端映射到确定的注册，再验证原始请求。
var notification = await gateway.VerifyNotificationAsync(endpoint.Binding, raw, ct);
```

[选择扩展方法](../src/GlobalPay.Core/Merchants/PaymentPreparation.cs)把注册键作为条件交给网关。渠道的 `Describe` 必须提供无密钥的准备规则，否则按键选择报 `MERCHANT_CONFIG_INVALID`。选择完成时，`selection.Request` 已包含有效产品、原绑定、可预生成的渠道编号和元数据快照。

宿主应把完整请求、`SelectedRoute`、`SelectionFingerprint` 与绑定和版本一起预留。按选择提交时检查绑定一致性、路由和指纹，再以当前配置复核交易条件。仅保存查单字段适合重启后核对，不能据此还原未发送的预留。指纹不授予操作权限。早期描述符的兼容路径与 v1 至 v5 适用范围见[预留迁移](../MIGRATION.md#从旧的-21-预览版迁移预留)。

## 3. 组件与依赖

```mermaid
flowchart TB
    App["业务系统 · 授权、订单、对账"] --> G["IPaymentGateway"]
    G -->|新交易选择| D["显式键点查或授权目录 · 无密钥描述符"]
    D --> R["IPaymentRouter · 纯规则选择"]
    R -->|选定绑定| App
    G -->|持绑定执行| V["PaymentProviderResolver"]
    D --> S["配置来源选择"]
    V -->|身份、状态、版本| S
    S --> A["固定配置快照"]
    S --> B["宿主 Store · 数据库或配置中心"]
    V -->|固定来源| A
    A --> P["Airwallex / MoMo / ZaloPay"]
    V -->|外部来源| C["按地址与版本复用实例"]
    C -->|缺少匹配实例| F["IPaymentProviderFactory"]
    F --> P
    C -->|命中| P
    P --> H["共享 IPaymentHttpTransport"]
```

图中箭头表示运行时调用。编译依赖仍为 `DI → Core`、`各渠道包 → Core`。宿主负责组合，不增加必装包。

| 位置 | 职责 | 生命周期与约束 |
| --- | --- | --- |
| Core · `IPaymentGateway` | 选择绑定、校验请求、分派支付与可选能力、保留原异常语义 | 单例，无当前租户或当前商户字段。只有操作期间持有 Provider |
| Core · 目录与路由 | 异步获取授权范围内的无密钥描述符。路由器对候选快照执行筛选和排序 | 选择过程不加载所有商户密钥，不登录渠道。自定义路由返回的候选仍须复核 |
| Core · `PaymentProviderResolver` | 每次执行检查身份、版本和状态，协调缓存与工厂 | 解析器和缓存为内部组件。调用方不管理 Provider 生命周期 |
| Core · `IPaymentConfigurationStore` | 定义外部注册的版本查询和按版本完整加载。固定注册直接来自网关内的快照 | 仅按键接入可省略目录。列举、自动路由和跨商户聚合需要外部 Store 同时实现 `IPaymentRegistrationDirectory` |
| Core · `IPaymentProviderFactory` | 接收已校验配置与共享传输层，按渠道构造原有 Provider | 渠道包实现无状态工厂。构造后核对 `ProviderKey`、`Descriptor.ChannelKey` 和环境 |
| DI 包 | 组合网关、来源、工厂、配置读取作用域和传输层 | 单例通过 `IServiceScopeFactory` 为外部读取创建独立作用域。释放前复制所需快照，不缓存 DbContext、请求服务或用户信息 |
| 宿主 | 商户授权、配置写入与密钥管理、保存交易、回调去重、履约、对账 | SDK 保持与 ORM、数据库和消息系统解耦。独立构建器使用同一 Core 管线，接收宿主管理的配置来源实例 |

## 4. 如何确定商户并执行操作

### 4.1 一笔交易需要保存什么

| 对象 | 关键字段 | 用途 |
| --- | --- | --- |
| 授权范围 `PaymentScope` | 服务端租户、环境、允许的注册范围 | 约束选路和目录查询。显式指定注册键也必须在此范围内 |
| 商户地址 | `TenantId + UseSandbox + ProviderKey` | 业务选商户。沿用 [PaymentProviderKey](../src/GlobalPay.Core/Primitives/PaymentProviderKey.cs) 去首尾空格、大小写不敏感规则，拒绝空键和标准化重复键 |
| 交易绑定 `PaymentBinding` | 商户地址、稳定 `RegistrationId`、`ChannelKey`、收款主体标识、支付登录账户与代收账户（如有） | 在首次发送前持久化，如实恢复原注册。它不含密钥、Provider 引用、配置来源或当前令牌，也不能替代授权 |
| 选择结果 `PaymentSelection` | 绑定、选定时的 `Revision`、有效支付产品和校验后的创建请求 | 供宿主预留支付尝试。版本用于审计，轮换凭据后仍可为同一主体处理原单 |
| 宿主交易记录 | 原绑定、尝试号、业务订单号、渠道订单号与请求号、已确认交易号、金额币种及精度、退款号和退款请求号 | 按[交易标识模型](../src/GlobalPay.Core/Models/TransactionIdentifiers.cs)区分用途。多个注册共用真实收款主体时，唯一约束覆盖该主体和环境。另按业务单限制履约次数 |

`ProviderKey = awx-hk` 表示一个注册，`ChannelKey = airwallex` 表示一种协议。请求的 `ProviderOptions.ProviderKey` 表示渠道。现有 `PaymentIdentifiers.ValidateFor` 只核对注册键和可选订单号。宿主必须在**每次**操作前核查当前主体与订单归属，禁止从前端直接反序列化绑定后调用网关。

### 4.2 固定、动态和混合配置的归属规则

1. **唯一来源。** 启动时按租户、环境和注册键声明归属。固定地址由本地快照负责，外部 Store 只接受其余已授权地址。固定地址清单参与宿主配置写入校验。混合部署启动时对固定键逐个查重，无须读取全部数据库商户。发现双重归属或不能确认唯一性时阻止该范围启用。
2. **失败不换来源。** 归属在读取前确定。查不到配置、读取超时、已停用或验签失败均终止该操作。禁止按固定优先、数据库优先或遍历密钥兜底。固定商户撤出时先保留地址占用记录，直到完成正式交接，防止同名记录接管旧单。
3. **同主体迁库。** 以 `T / production / awx-hk` 为例，保持注册 ID、商户身份、渠道和账户不变。先以非活动记录导入数据库，比对描述符与回调映射。暂停该地址的新请求，排空在途操作，切换所有节点的归属并提高版本下限，验证后恢复。旧订单继续使用原绑定。切换期间回调由宿主暂存原始输入并在许可的验证时限内处理，或按渠道约定重投。
4. **换主体。** 更换收款主体、渠道、登录账户或代收账户时创建新注册和新键。禁止复用已撤销的 ID 或把旧单改指新商户。配置版本与来源可以变，收款主体不能随默认配置变化。

### 4.3 选择、执行与扩展契约

| 2.x 契约 | 行为 |
| --- | --- |
| `ResolveBindingAsync(scope, key, request, ct)` 和 `CreatePaymentAsync(selection, ct)` | 复用原接口的扩展方法。先准备有效产品与编号，预留完成后提交选定请求 |
| `ResolveBindingAsync(scope, criteria, request, ct)` | 显式键按地址读取。自动路由先合并金额、币种、产品和渠道约束，再异步读取授权范围内的完整候选快照。两种选择都返回 `PaymentSelection`，不创建渠道订单 |
| `CreatePaymentAsync / QueryPaymentAsync / RefundAsync / QueryRefundAsync` | 接受原绑定、对应请求和取消令牌。执行前对照注册身份、状态、交易标识和能力。新支付复核选定产品，历史操作按原产品与渠道约束处理。冲突时不重新选路 |
| [GetCapabilitiesAsync](../src/GlobalPay.Core/Gateway/PaymentCapabilities.cs) | 按原绑定读取同一版本的无密钥描述、状态与可用操作，不执行路由、商户目录扫描、凭据加载或渠道请求 |
| [PrepareRefundAsync](../src/GlobalPay.Core/Gateway/RefundPreparation.cs) | 解析一次原绑定，委托渠道本地校验并确定请求号。只补齐绑定和退款请求号。由宿主在同一事务内占用余额并保存标识，见[退款流程](refund-recovery.md) |
| [FindPaymentAsync](../src/GlobalPay.Core/Gateway/PaymentLookup.cs) | 接受原绑定和 `QueryPaymentRequest`。网关校验身份，按渠道能力补查，并复核返回的业务单号、尝试、订单标识与金额。查无匹配可返回 `null`，不确定或失败不会触发重建 |
| `VerifyNotificationAsync(binding, raw, ct)` | 指定绑定验签，保留[支付、退款与未知通知](../src/GlobalPay.Core/Models/WebhookNotification.cs)。只有支付回调能力的渠道将已验证事件包装为 `PaymentNotification` |
| `GetAvailablePaymentMethodsAsync(binding, query, ct)` | 只查询指定商户。收银台尚未构造支付请求时，可从授权目录按键取得不含凭据的绑定。多商户聚合使用范围和分页，不把缓存键作为目录 |
| `IPaymentConfigurationStore.GetRevisionAsync` | 按地址读取同一快照中的身份、状态、版本和无密钥元数据。记录不存在与基础设施故障分开。撤销状态无需解密 |
| `IPaymentConfigurationStore.LoadAsync` | 按绑定和预期版本读取不可变渠道配置。并发更新导致版本不符时返回 `null`，解析器最多尝试三轮 |
| `IPaymentProviderFactory.Create` | 根据受信任的渠道配置和共享传输层构建实例。校验失败不发布。宿主提交配置变更后通知各节点失效，缓存管理不进入网关的业务接口 |

**路由与目录。** [解析器](../src/GlobalPay.Core/Merchants/PaymentProviderResolver.cs)按显式键点查，自动选择使用完整授权快照。目录需逐页保持相同的 `SnapshotId`，不能重复游标、注册键或稳定 ID。授权检查和候选计数包含非活跃注册。固定和外部记录共同计数，超过上限报 `MERCHANT_SCOPE_TOO_LARGE`。缺少外部目录报 `MERCHANT_DIRECTORY_REQUIRED`。只有 `Active` 记录参与[路由](../src/GlobalPay.Core/Routing/DefaultPaymentRouter.cs)。同一渠道有多个候选时，应按业务授权收窄范围或显式指定注册键。

**支付方式聚合。** [聚合实现](../src/GlobalPay.Core/Gateway/ScopedPaymentMethods.cs)先验证完整目录，再排除环境或固定币种必然不匹配的商户。仅当币种限制跨产品、跨版本都成立时才能设置 `HasFixedPaymentCurrencies`。报告的 `PrefilteredCount` 只统计被预筛掉的活跃商户。剩余商户还要解析实例并实际查询。

- `GetAllAvailablePaymentMethodsAsync` 逐家查询，首次失败即停止。
- `GetPaymentMethodsReportAsync` 分批并发，按目录顺序合并结果。每家商户的 `GlobalPayException` 进入 `BindingFailures`。超出支付方式上限的整组结果记为 `PAYMENT_METHOD_LIMIT`。目录错误或调用方取消仍可终止整次查询。

**统一补查。** `IPaymentGateway` 上的扩展委托给可选的 `IPaymentLookupGateway`。内置网关只解析一次原绑定，通过 `IPaymentLookupProvider` 补查。Airwallex 的[按商户单号搜索](airwallex-recovery.md)在渠道内部实现，无需注册 `PaymentOperation`。Core 不按渠道名分支。见[调用路径对比图](public-api-review.md)。成功结果须含类型化标识，且原绑定、商户单号与已知渠道订单号一致。旧版顶层 `MerchantOrderId` 可能是渠道编号，业务单号从 `Identifiers.MerchantOrderId` 读取。网关仅在渠道返回后补齐绑定，不会为缺少授权证据的 MoMo 查询补造授权。对结果为空、仍在处理和查询失败分别处理，详见[统一补查约定](../README.zh-CN.md#建单中断后统一补查)。

**渠道扩展。** 通用操作由网关直接提供。银行列表、ZaloPay 预生成编号等专有操作由渠道包提供强类型网关扩展，在注册渠道时显式绑定请求类型、处理方法和操作权限。扩展通过同一网关实现的操作分派契约提交数据，Core 不引用渠道类型。网关执行身份与状态检查后才把实例交给已注册的处理方法。能力缺失时明确拒绝，不能改用其他渠道。业务方拿到结果，不能传入任意委托或长期持有 Provider。原始授权 HTTP 调用需要独立的受信任接入策略，未解决前不迁移依赖该能力的宿主。

### 按原绑定发现渠道能力

订单页先由服务端检查当前用户能否访问原单，再把保存的 `PaymentBinding` 交给 [GetCapabilitiesAsync](../src/GlobalPay.Core/Gateway/PaymentCapabilities.cs)。它与交易路径共用[解析器](../src/GlobalPay.Core/Merchants/PaymentProviderResolver.cs)和[版本缓存](../src/GlobalPay.Core/Merchants/VersionedProviderCache.cs)。租户、环境、商户键决定地址，稳定注册 ID、渠道、商户、受托账户和登录账户都要与原绑定一致。不要接受浏览器指定的绑定。需要选择新商户时，先按已授权的 `PaymentScope` 查活跃注册。

| 能力标志 | 启用条件 | Draining |
| --- | --- | --- |
| `CreatePayment` | 三渠道的支付注册。外部 MoMo 和 ZaloPay 还需要配置可信 HTTPS 回调地址 | 关闭 |
| `QueryPaymentMethods` | 三渠道的支付注册。具体产品按金额、币种和渠道设置过滤 | 关闭 |
| `QueryPayment`、`FindPayment`、`PrepareRefund`、`Refund`、`QueryRefund` | 三渠道的支付注册。原单标识、金额、产品与退款限制仍由相应操作校验 | 保留 |
| `VerifyPaymentNotification` | MoMo、ZaloPay 以及已配置验签的 Airwallex | 保留 |
| `VerifyRefundNotification` | 已配置验签的 Airwallex。实际验签需核对事件与账户归属 | 保留 |
| `QueryBanks` | Airwallex 支付注册和银行查询操作 | 关闭 |
| `ManageWebhooks` | Airwallex 独立管理凭据和 `AddAirwallexWebhookManagement()` 注册的五项操作 | 关闭 |
| `ConfirmPayment` | MoMo 确认操作。生产环境还要求共享决策存储。沙箱可使用实例内互斥 | 保留，限已有授权 |
| `GenerateOrderId` | ZaloPay 订单取号操作 | 关闭 |
| `GenerateRefundRequestId`、`ValidateRefund` | ZaloPay 对应的取号、校验操作 | 保留 |

**配置与当前可用性。** `PaymentProviderDescriptor.Capabilities` 表示这一版本的配置声明。网关还会检查注册状态、外部回调约束及本进程实际注册的扩展操作。只注册渠道实例时不会自动注册专用操作。相同渠道、相同签名的另一操作不能代替原操作。ZaloPay 的 `PrepareRefund` 表示统一准备入口，旧别名 `PrepareZaloPayRefundAsync` 仍依赖专用操作。自定义描述未声明能力时按 `None` 处理，不影响旧调用。详见[迁移步骤](../MIGRATION.md#接入渠道能力发现)。

**调用与失效。** `PaymentCapabilities` 包含 `Binding`、`Revision`、`State` 和 `Available`。[示例](../README.zh-CN.md#查询商户可用的渠道能力)使用 `Supports` 检查组合。默认每次读权威元数据，配置正数 `MetadataLifetime` 后允许合并并发读取和短时旧结果。变更提交后对每个节点调用 `Invalidate(address, revision)`。进程重启时从已提交的角色、回调和版本重建描述。快照仅供提示，不能替代交易鉴权、余额预留或验签，也不能直接跨进程恢复操作引用。

**异常处理。** 撤销、身份不匹配、配置缺失或存储超时按下文错误码处理，禁止把错误转成其他账户的能力。调用者取消只退出自己的等待。参见[账户与并发测试](../tests/GlobalPay.UnitTests/CapabilityConcurrencyTests.cs)和[跨进程验证](../tests/GlobalPay.UnitTests/MerchantProcessTests.cs)。

## 5. 配置读取、轮换与停用

### 每次请求是否查库

固定来源每次读取进程内快照，原进程不会自动感知配置文件被编辑。**外部来源默认逐次校验，按版本缓存 Provider。** 宿主 Store 可直接查配置库的元数据。同版本实例命中时只读身份、状态、版本和无密钥描述，复用现有配置和仍有效的 Airwallex 令牌。新支付的绑定选择与提交是两次独立检查，默认策略下，提交校验开始前已生效的停用会阻止创建。冷启动时只加载所选商户。

| 读取策略 | 热路径成本 | 变更可见性与适用条件 |
| --- | --- | --- |
| 逐次校验，默认启用 | 每次操作一次权威元数据读取，同版本复用实例 | 校验开始前已提交的变更必须可见。要求 Store 提供相应读一致性，不能依赖可能落后的副本 |
| 限时缓存，显式选择 | 有效期内可免读库，过期或失效后重新校验 | 仅适用于允许短暂旧配置的业务。宿主明确最长可接受延迟 `T`，按读取开始时间设置绝对过期，命中不续期。收到事件立即失效，丢失事件靠到期补查 |

若要求停用后所有节点立即拒绝新操作，选逐次校验并使用权威读源。两种策略均无法撤销已经发往渠道的请求。严格限制外发时，宿主还要在切换时暂停受理、等待在途请求结束并核对结果。如无法满足允许的停用延迟，禁止启用限时缓存。

#### 部署与失效验收

- `Invalidate(address, 12)` 会给未加载或已淘汰的地址保留版本下限。版本 11 的点查和目录记录会被拒绝。通知历史按不同地址首次进入队列的顺序淘汰，最多保留 `MaxEntries` 个地址，独立于实例容量。重复通知不会降低版本下限，普通目录扫描不会挤占通知历史。进程重启和历史淘汰均可能丢失下限，冷读和版本检查始终使用权威读源。
- 保存身份、状态、修订及变更事件时使用同一事务。提交后向所有网关实例投递地址和最低修订号，包括停用事件。每个节点单独保存已成功处理的游标，支持重放、重复和乱序。SQLite 示例初始化时增加 `merchant_consumers`。每个并行网关用独立且稳定的节点 ID 定期调用 `ApplyPendingChanges`，每批最多 100 条，整批投递成功后才推进游标。持续读取到游标不再前进，监控消费延迟。有独立游标表的宿主可继续用 `ApplyChanges`。
- 限时缓存节点漏收消息时，到期前可能继续命中。`MetadataLifetime` 只约束缓存本身，无法弥补数据库复制滞后。用 `OnStoreReadCompleted` 观察读取排队、耗时和错误。另由宿主监控副本延迟与未确认事件。
- [SQLite 宿主](../samples/Host/SqliteAirwallexStore.cs)始终从主库获取目录、版本和状态。可选 `configurationReplicaPath` 仅供按绑定和指定版本读取密钥引用，副本未追平则拒绝使用旧密钥。取回密钥后再检查主库状态。此检查发生在一次完整加载内，额外增加一次主库查询。[多进程用例](../tests/GlobalPay.UnitTests/MerchantProcessTests.cs)使用独立子进程和两个数据库文件控制复制进度。

支付登录账户是独立的稳定身份。启用前先按[存储迁移步骤](../MIGRATION.md#升级-airwallex-登录与补查)更新主库、副本和旧节点。点查、目录、配置加载、订单恢复、端点绑定与轮换都保留 `LoginAsAccountId`。同一个 Client ID 或相同商户订单号不能作为跨注册共享令牌或结果的依据。订阅管理使用独立令牌。
- 上线演练应覆盖空缓存、淘汰、读源落后或不可用、漏发与补发、双节点同时加载时轮换密钥或撤销。用模拟传输确认已失效的旧加载不会发起登录。真实集群中还要检查每台节点是否接收到已提交的版本。

默认按键流程中，MoMo 和 ZaloPay 的选择与提交各读一次元数据。三渠道退款准备和发送分别重新检查原商户，正常情况下各读一次元数据，按原绑定查单只读一次。首次加载完整配置一次，同版本命中不再加载。目录分页、混合启动冲突检查和配置并发更新产生的额外读取单独统计。

每个网关用 `MaxConcurrentMetadataReads` 限制点查与分页，`MaxConcurrentLoads` 单独限制完整读取，默认分别为 16。排队计入 `LoadTimeout`。调用方超时后，尚未结束的 Store 操作继续占用名额。`OnStoreReadCompleted` 报告调用方可见的读取种类、是否已开始、排队时间、总耗时和错误码，不传配置对象。

### 缓存与并发约束

[版本缓存](../src/GlobalPay.Core/Merchants/VersionedProviderCache.cs)通过并发字典查找槽位。热命中只需该地址的锁。新增、移除、空闲扫描和显式失效通过维护锁协调。需要两层锁时，先拿维护锁，再拿单个槽位锁。存储 I/O 和诊断回调在锁外执行。

1. **先检查归属。** 宿主在每次调用前授权。以完整 `PaymentAddress`（租户、环境、标准化注册键）定位缓存槽，条目保存含稳定注册 ID、渠道和主体的不可变绑定，以及版本、状态与 Provider。每次操作校验预期绑定。缓存命中也执行状态检查。
2. **按注册与版本合并加载。** `MetadataLifetime > TimeSpan.Zero` 时，同一网关中同一地址的并发点查在首次访问或到期刷新时共用一次 `GetRevisionAsync`。每个调用方独立校验绑定和商户状态。失效通知会隔离旧读取，单个调用方取消不会中断其他等待者。目录分页单独读取。两种模式下，同一地址、版本的一批并发冷请求只执行一次 `LoadAsync` 和一次工厂构造。逐次校验模式下，晚到操作独立核验版本，不能直接沿用早先开始的读。不同商户可并行，设置全局加载并发上限。共享加载独立超时，单个等待者取消只结束自己的等待。
3. **防止旧读覆盖。** 失效消息携带地址和最低版本。每个活跃槽记录加载任务和已知最低版本，新读到的版本和失效通知都只能提高下限。只有加载任务仍属于当前槽且返回版本不低于下限时才能发布或续期。读取 v7 途中收到 v8 时，丢弃迟到的 v7 并重新读取，忽略重复或乱序的旧通知。无法读取足够新的版本时拒绝操作。
4. **按版本替换。** 原子发布新实例，停止向后来请求分配旧实例。加载完成时复核实例和版本下限。已委派的操作结束后释放引用，旧实例退出缓存。不得修改共享 `Options`、跨商户复用认证令牌或销毁共享传输层。Airwallex 实例内部缓存的令牌随实例一起换代。
5. **限制缓存规模。** 无使用者且没有刷新或加载任务时，槽位才可淘汰。容量满时分区抽取最多 8 项，优先选择较久未访问的可用项，移除前复核占用和最后使用时间。抽样失败时短暂阻止新占用，全量扫描直到找到可用项。全部繁忙时拒绝新增，`CapacityRejected` 可辅助区分容量和存储故障。
6. **避免过早清理。** 空闲扫描由访问触发。扫描开始后刚被释放的槽位留到下一轮再检查。淘汰实例与失效历史分别计数。查无记录不做负缓存，读取失败后可重新加载，不向失败的请求交付旧实例。

[并发测试与历史数据](benchmarks/README.md)比较全局锁、独立锁、64 分片及加入采样淘汰后的实现。压测刻意区分单热点、多商户、频繁淘汰、逐次核验和模拟下单。用 `OnCacheResolved` 区分命中、等待合并、空闲和容量淘汰，用 `OnStoreReadCompleted` 追踪每次实际读取。两种回调默认关闭，启用后应快速返回并支持并发。

### 商户状态与失败处理

下表按 [网关](../src/GlobalPay.Core/Gateway/PaymentGateway.cs)与已注册操作的 `ActiveOnly` 标志划分。允许操作仍以渠道能力、凭据、服务器授权及原绑定一致为前提。

| 操作 | Active | Draining | Revoked |
| --- | --- | --- | --- |
| 按键读取注册、枚举和路由候选 | 可用 | 点查拒绝，列表排除 | 点查拒绝，列表排除 |
| 按原绑定查询可用能力 | 返回当前可用操作 | 只返回可保留的操作 | 拒绝 |
| 新支付、已有预留的首次发送、支付方式、银行和订阅管理 | 允许 | 拒绝 | 拒绝 |
| 原单查单、三渠道统一补查、退款准备、提交、查退、已启用的绑定验签 | 允许 | 保留原绑定时允许 | 拒绝 |
| [MoMo 确认或取消](../src/GlobalPay.Providers.Momo/MomoConfirmation.cs) | 允许 | 可处理已有授权 | 拒绝 |
| [ZaloPay 编号和预校验](../src/GlobalPay.Providers.ZaloPay/ZaloPayConfiguration.cs) | 允许 | 仅退款编号、预校验与准备，不能生成新支付单号 | 拒绝 |

`Draining` 期间从已授权的交易或端点记录恢复原绑定。迁移前应让所有手动确认进程连接同一份决策存储。紧急撤销时，隔离未核对的事件和订单，不再使用撤销凭据。

通过 `GlobalPayException.ProviderErrorCode` 区分 `MERCHANT_NOT_FOUND`、`MERCHANT_DISABLED`、`MERCHANT_BINDING_MISMATCH`、`MERCHANT_CONFIG_INVALID` 和 `MERCHANT_STORE_UNAVAILABLE`。对外隐藏租户与配置是否存在。需要读取配置却遇到超时、解密失败或非法版本时，终止本次调用，不尝试其他注册。保留 `OperationCanceledException`、`WebhookSignatureException`、`PaymentProtocolException` 和渠道异常的原有语义。仅配置读取可有限重试，网关不得自动重发结果不明的支付或退款。

**配置保护。** 宿主使用 `ChannelKey + SchemaVersion` 选择明确的配置类型，管理版本化密钥引用与解密。凭据、状态或产品变化均递增版本，变更记录与配置同事务提交。时钟委托由代码注入，限制自定义渠道地址和通知地址。采用显式工厂和源生成 JSON 元数据，禁止配置指定任意 CLR 类型。日志与失效消息仅记录必要标识和版本，不记录凭据、原始配置或完整回调。

## 6. 渠道差异与回调边界

2.1 预览版的 `VerifyNotificationAsync` 一次只验证一个受信任绑定。Airwallex 可显式启用远程订阅管理。平台事件中的代收账户检查仍基于调用前选定的绑定。按一个订阅验签后再从多家商户中选择的方案尚未实现。详见[Webhook 架构](webhook-architecture.md)与[兼容性评审](webhook-compatibility-review.md)。

统一网关的每个回调入口由服务端映射到唯一绑定。端点参数只能用于查找候选，验签前不信任正文中的租户、商户、账户或订单号。先限制请求体和访问频率，再按原始输入调用指定渠道验签。验签后核对账户、订单、金额、币种和事件归属。映射缺失、匹配多条或验签失败时停止处理，禁止遍历全部商户密钥试签。

| 渠道 | 必须保持的原有语义 | 统一网关的放行条件 |
| --- | --- | --- |
| [Airwallex](../src/GlobalPay.Providers.Airwallex/AirwallexPaymentProvider.cs) 与 [通知验证](../src/GlobalPay.Providers.Airwallex/AirwallexWebhooks.cs) | 支付、查单、退款保持同一代收账户。验签以 `WebhookAccountId ?? OnBehalfOfAccountId` 核对外层账户 | 跨账户通知另核对[对象账户](webhook-architecture.md#airwallex-支付与退款账户核对)。成功意图需实扣等于订单金额才可确认。退款核对原退款预留 |
| [MoMo](../src/GlobalPay.Providers.Momo/MomoPaymentProvider.cs) | IPN 验签后核对合作伙伴号。业务订单、`orderId`、`requestId`、授权和已确认成交流水分开保存 | 只有原绑定查单可获得手动确认凭据。生产使用共享决策存储，出站前互斥预留。超时或重启后先查原单。退款成功需有有效流水及正金额 |
| [ZaloPay](../src/GlobalPay.Providers.ZaloPay/ZaloPayPaymentProvider.cs) | 请求用 Key1，回调用 Key2 并核对 AppId。创建、退款和查询对日期及标识的要求不同 | 使用 `ResolveBindingAsync`、`PrepareRefundAsync` 和 `QueryRefundAsync`。预留前生成和校验 ID，随预留一起持久化，退款受理保留 `Pending`，跨日仍用原 `m_refund_id` 查询 |

**密钥轮换。** 当前每个绑定仅接受当前有效的验签配置。换密钥时要安排延迟通知的查单与人工复核。若渠道接入要求新旧签名重叠，应先完成同一注册内限定密钥版本及有效期的验签支持再迁移该商户。旧验签材料不能用于支付或退款，紧急撤销不得保留宽限期。

## 7. 当前实现与上线边界

[默认配置](../src/GlobalPay.Core/Merchants/PaymentConfiguration.cs)限制每个网关的配置缓存为 1,024 项，空闲回收时间为 15 分钟，最多并行加载 16 份配置，单次读取超时 10 秒。外部目录每页 100 项，单次最多 1,000 个候选。部分结果查询每批最多 4 个商户，累计最多 10,000 个支付方式。超过候选上限时缩小授权范围。严格聚合遇错停止，报告模式通过 `BindingFailures` 指明不完整的商户。

**区分两类超时。** [配置读取](../src/GlobalPay.Core/Merchants/StoreRead.cs)的限时包括排队。DI [作用域](../src/GlobalPay.Extensions.DependencyInjection/ScopedConfigurationStore.cs)保留至实际读取返回。[默认 HTTP 传输](../src/GlobalPay.Core/Http/DefaultPaymentHttpTransport.cs)的 30 秒限时覆盖读取正文，响应默认上限为 1 MiB。自备客户端设置更短时限或更低容量时取较严格值。出站后遇到超时、取消或 `RESPONSE_TOO_LARGE` 时，保留预留并核对渠道结果。

数据分区、授权、密钥管理、事务预留、事件分发与补偿调度由宿主负责。当前未内置远程消息总线、通用 ORM 或跨版本双密钥宽限策略。离线验证范围与生产放行条件见[影响与兼容性评审](payment-gateway-v2-impact.md)。
