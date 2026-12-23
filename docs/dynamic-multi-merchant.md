# GlobalPay.Sdk 2.1 预览版 | 统一支付网关与动态多商户

**本仓库已实现单网关架构。** 业务系统只注入 `IPaymentGateway`。固定配置、数据库和配置中心共用商户绑定、路由、实例解析和渠道执行流程。商户配置来源由应用启动时配置，业务代码按订单绑定调用。

本文替代 `b209635` 中的双网关提案。`2.0.0` 是破坏性主版本。当前代码支持固定、外部和混合配置。已有 2.0 调用方请先读[迁移指南](../MIGRATION.md)。验证范围为本地构建、数据库样例与模拟渠道，实际商户沙箱验证及切流由部署方执行。具体破坏性变更、隔离实验、迁移步骤和上线条件见[现有架构影响与兼容性评审](payment-gateway-v2-impact.md)。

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

[中英文接入示例](../README.zh-CN.md)包含可编译代码。以下片段说明与宿主订单服务的协作顺序，`orders` 由应用实现。`scope` 来自服务端授权，`request` 已包含稳定尝试号与该渠道所需的请求号。ZaloPay 的 `app_trans_id` 由渠道在选择时直接生成并校验。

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

`ResolveBindingAsync` 返回选定绑定、选定版本和经过产品约束校验的请求。按键重载要求通过渠道 `Describe` 提供无密钥准备规则。保存 `SelectedRoute` 条件、`SelectionFingerprint`、稳定标识及金额。发送前复核产品和回调摘要。指纹只用于检测变化，宿主仍须校验业务归属。已有可靠绑定时可以直接提交，网关仍核验身份和状态。自动路由与显式选择最终都产生相同的绑定。重试先读已保存的交易，不能按今天的默认商户重新选路。

## 3. 组件与依赖

```mermaid
flowchart TB
    App["业务系统 · 授权、订单、对账"] --> G["IPaymentGateway"]
    G -->|新交易选择| D["商户目录 · 只读描述符"]
    D --> R["IPaymentRouter · 纯规则选择"]
    R -->|选定绑定| App
    G -->|持绑定执行| V["PaymentProviderResolver"]
    D --> S["配置来源选择"]
    V -->|身份、状态、版本| S
    S --> A["固定配置快照"]
    S --> B["宿主 Store · 数据库或配置中心"]
    V --> C["按注册和版本复用实例"]
    C -->|缺少匹配实例| F["IPaymentProviderFactory"]
    F --> P["Airwallex / MoMo / ZaloPay"]
    C -->|命中| P
    P --> H["共享 IPaymentHttpTransport"]
```

图中箭头表示运行时调用。编译依赖仍为 `DI → Core`、`各渠道包 → Core`。宿主负责组合，不增加必装包。

| 位置 | 职责 | 生命周期与约束 |
| --- | --- | --- |
| Core · `IPaymentGateway` | 选择绑定、校验请求、分派支付与可选能力、保留原异常语义 | 单例，无当前租户或当前商户字段。只有操作期间持有 Provider |
| Core · 目录与路由 | 异步获取授权范围内的无密钥描述符。路由器对候选快照执行筛选和排序 | 选择过程不加载所有商户密钥，不登录渠道。自定义路由返回的候选仍须复核 |
| Core · `PaymentProviderResolver` | 每次执行检查身份、版本和状态，协调缓存与工厂 | 解析器和缓存为内部组件。调用方不管理 Provider 生命周期 |
| Core · `IPaymentConfigurationStore` | 定义获取注册元数据和指定版本快照的契约。固定来源以内存快照实现，同样遵守身份校验 | 宿主提供外部实现。通过可选的目录契约支持范围查询，按键读取即可接入显式支付 |
| Core · `IPaymentProviderFactory` | 接收已校验配置与共享传输层，按渠道构造原有 Provider | 渠道包实现无状态工厂。构造后核对 `ProviderKey`、`Descriptor.ChannelKey` 和环境 |
| DI 包 | 组合网关、来源、工厂、配置读取作用域和传输层 | 单例通过 `IServiceScopeFactory` 为外部读取创建独立作用域。释放前复制所需快照，不缓存 DbContext、请求服务或用户信息 |
| 宿主 | 商户授权、配置写入与密钥管理、保存交易、回调去重、履约、对账 | SDK 保持与 ORM、数据库和消息系统解耦。独立构建器使用同一 Core 管线，接收宿主管理的配置来源实例 |

## 4. 如何确定商户并执行操作

### 4.1 一笔交易需要保存什么

| 对象 | 关键字段 | 用途 |
| --- | --- | --- |
| 授权范围 `PaymentScope` | 服务端租户、环境、允许的注册范围 | 约束选路和目录查询。显式指定注册键也必须在此范围内 |
| 商户地址 | `TenantId + Environment + ProviderKey` | 业务选商户。沿用 [PaymentProviderKey](../src/GlobalPay.Core/Primitives/PaymentProviderKey.cs) 去首尾空格、大小写不敏感规则，拒绝空键和标准化重复键 |
| 交易绑定 `PaymentBinding` | 商户地址、稳定 `RegistrationId`、`ChannelKey`、收款主体标识、已授权的代收账户（如有） | 在首次发送前持久化，如实恢复原注册。它不含密钥、Provider 引用、配置来源或当前令牌，也不能替代授权 |
| 选择结果 `PaymentSelection` | 绑定、选定时的 `Revision`、有效支付产品和校验后的创建请求 | 供宿主预留支付尝试。版本用于审计，轮换凭据后仍可为同一主体处理原单 |
| 宿主交易记录 | 原绑定、尝试号、业务订单号、渠道订单号与请求号、已确认交易号、金额币种及精度、退款号和退款请求号 | 唯一约束按租户、环境和交易类型划分，渠道标识按注册分区。沿用 [交易标识模型](../src/GlobalPay.Core/Models/TransactionIdentifiers.cs) |

`ProviderKey = awx-hk` 表示一个注册，`ChannelKey = airwallex` 表示一种协议。请求的 `ProviderOptions.ProviderKey` 表示渠道。现有 `PaymentIdentifiers.ValidateFor` 只核对注册键和可选订单号。宿主必须在**每次**操作前核查当前主体与订单归属，禁止从前端直接反序列化绑定后调用网关。

### 4.2 固定、动态和混合配置的归属规则

1. **唯一来源。** 启动时按租户、环境和注册键声明归属。固定地址由本地快照负责，外部 Store 只接受其余已授权地址。固定地址清单参与宿主配置写入校验。混合部署启动时对固定键逐个查重，无须读取全部数据库商户。发现双重归属或不能确认唯一性时阻止该范围启用。
2. **失败不换来源。** 归属在读取前确定。查不到配置、读取超时、已停用或验签失败均终止该操作。禁止按固定优先、数据库优先或遍历密钥兜底。固定商户撤出时先保留地址占用记录，直到完成正式交接，防止同名记录接管旧单。
3. **同主体迁库。** 以 `T / production / awx-hk` 为例，保持注册 ID、商户身份、渠道和账户不变。先以非活动记录导入数据库，比对描述符与回调映射。暂停该地址的新请求，排空在途操作，切换所有节点的归属并提高版本下限，验证后恢复。旧订单继续使用原绑定。切换期间回调由宿主暂存原始输入并在许可的验证时限内处理，或按渠道约定重投。
4. **换主体。** 更换收款主体、渠道或代收账户时创建新注册和新键。禁止复用已撤销的 ID 或把旧单改指新商户。配置版本与来源可以变，收款主体不能随默认配置变化。

### 4.3 选择、执行与扩展契约

| 2.x 契约 | 行为 |
| --- | --- |
| `ResolveBindingAsync(scope, key, request, ct)` 和 `CreatePaymentAsync(selection, ct)` | 复用原接口的扩展方法。先准备有效产品与编号，预留完成后提交选定请求 |
| `ResolveBindingAsync(scope, criteria, request, ct)` | 显式键按地址读取。自动路由先合并金额、币种、产品和渠道约束，再异步读取授权范围内的完整候选快照。两种选择都返回 `PaymentSelection`，不创建渠道订单 |
| `CreatePaymentAsync / QueryPaymentAsync / RefundAsync / QueryRefundAsync` | 接受原绑定、对应请求和取消令牌。执行前对照注册身份、状态、交易标识和能力。新支付复核选定产品，历史操作按原产品与渠道约束处理。冲突时不重新选路 |
| `VerifyNotificationAsync(binding, raw, ct)` | 指定绑定验签，保留[支付、退款与未知通知](../src/GlobalPay.Core/Models/WebhookNotification.cs)。只有支付回调能力的渠道将已验证事件包装为 `PaymentNotification` |
| `GetAvailablePaymentMethodsAsync(binding, query, ct)` | 只查询指定商户。收银台尚未构造支付请求时，可从授权目录按键取得不含凭据的绑定。多商户聚合使用范围和分页，不把缓存键作为目录 |
| `IPaymentConfigurationStore.GetRevisionAsync` | 按地址读取同一快照中的身份、状态、版本和无密钥元数据。记录不存在与基础设施故障分开。撤销状态无需解密 |
| `IPaymentConfigurationStore.LoadAsync` | 按绑定和预期版本读取不可变渠道配置。并发更新导致版本不符时返回 `null`，解析器最多尝试三轮 |
| `IPaymentProviderFactory.Create` | 根据受信任的渠道配置和共享传输层构建实例。校验失败不发布。宿主提交配置变更后通知各节点失效，缓存管理不进入网关的业务接口 |

**路由和聚合。** 目录按租户、环境与授权范围返回同一版本的描述符。分页时先完成一致的候选筛选，再选择优先级和注册键。保留[原路由规则](../src/GlobalPay.Core/Routing/DefaultPaymentRouter.cs)的金额、产品、钱包、歧义与环境检查。目录缺失、版本不一致或候选被截断时拒绝自动路由，不能只在已加载实例中选择。聚合支持指定范围、结果上限、取消和有限并发。保留遇错即停与显式部分结果两种语义，部分结果按完整绑定报告失败。

**渠道扩展。** 通用操作由网关直接提供。银行列表、ZaloPay 预生成编号等专有操作由渠道包提供强类型网关扩展，在注册渠道时显式绑定请求类型、处理方法和操作权限。扩展通过同一网关实现的操作分派契约提交数据，Core 不引用渠道类型。网关执行身份与状态检查后才把实例交给已注册的处理方法。能力缺失时明确拒绝，不能改用其他渠道。业务方拿到结果，不能传入任意委托或长期持有 Provider。原始授权 HTTP 调用需要独立的受信任接入策略，未解决前不迁移依赖该能力的宿主。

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
- 上线演练应覆盖空缓存、淘汰、读源落后或不可用、漏发与补发、双节点同时加载时轮换密钥或撤销。用模拟传输确认已失效的旧加载不会发起登录。真实集群中还要检查每台节点是否接收到已提交的版本。

默认按键流程中，MoMo 和 ZaloPay 的选择与提交各读一次元数据。ZaloPay 退款准备和发送各读一次，按原绑定查单只读一次。首次加载完整配置一次，同版本命中不再加载。目录分页、混合启动冲突检查和配置并发更新产生的额外读取单独统计。

每个网关用 `MaxConcurrentMetadataReads` 限制点查与分页，`MaxConcurrentLoads` 单独限制完整读取，默认分别为 16。排队计入 `LoadTimeout`。调用方超时后，尚未结束的 Store 操作继续占用名额。`OnStoreReadCompleted` 报告调用方可见的读取种类、是否已开始、排队时间、总耗时和错误码，不传配置对象。

### 缓存与并发约束

1. **先检查归属。** 宿主在每次调用前授权。以完整 `PaymentAddress`（租户、环境、标准化注册键）定位缓存槽，条目保存含稳定注册 ID、渠道和主体的不可变绑定，以及版本、状态与 Provider。每次操作校验预期绑定。缓存命中也执行状态检查。
2. **按注册与版本合并加载。** `MetadataLifetime > TimeSpan.Zero` 时，同一网关中同一地址的并发点查在首次访问或到期刷新时共用一次 `GetRevisionAsync`。每个调用方独立校验绑定和商户状态。失效通知会隔离旧读取，单个调用方取消不会中断其他等待者。目录分页单独读取。两种模式下，同一地址、版本的一批并发冷请求只执行一次 `LoadAsync` 和一次工厂构造。逐次校验模式下，晚到操作独立核验版本，不能直接沿用早先开始的读。不同商户可并行，设置全局加载并发上限。共享加载独立超时，单个等待者取消只结束自己的等待。
3. **防止旧读覆盖。** 失效消息携带地址和最低版本。每个活跃槽记录加载任务和已知最低版本，新读到的版本和失效通知都只能提高下限。只有加载任务仍属于当前槽且返回版本不低于下限时才能发布或续期。读取 v7 途中收到 v8 时，丢弃迟到的 v7 并重新读取，忽略重复或乱序的旧通知。无法读取足够新的版本时拒绝操作。
4. **按版本替换。** 原子发布新实例，停止向后来请求分配旧实例。加载完成时复核实例和版本下限。已委派的操作结束后释放引用，旧实例退出缓存。不得修改共享 `Options`、跨商户复用认证令牌或销毁共享传输层。Airwallex 实例内部缓存的令牌随实例一起换代。
5. **限制缓存和并发规模。** 配置最大条目数、闲置回收、加载超时与并发上限。回收缓存槽时隔离旧任务，防止回填。无在途任务后释放缓存槽，显式通知的版本下限按独立容量保留。下一次冷读必须走权威源。首期不缓存缺失记录。失败任务清除后允许后续请求重新加载，未通过校验不得用旧实例兜底。

### 商户状态与失败处理

| 状态 | 新支付 | 原单查单、退款与退款查询 | 绑定回调 |
| --- | --- | --- | --- |
| `Active` | 允许 | 按渠道能力和授权允许 | 启用时验签 |
| `Draining` 停止新收款 | 拒绝，含预留后尚未提交的创建 | 只允许核对过原绑定的存量订单 | 允许验签与核对原单 |
| `Revoked` 紧急撤销 | 拒绝 | 拒绝使用该凭据，转人工或受控对账 | 禁止继续采用被撤销密钥，隔离待核对 |

通过 `GlobalPayException.ProviderErrorCode` 区分 `MERCHANT_NOT_FOUND`、`MERCHANT_DISABLED`、`MERCHANT_BINDING_MISMATCH`、`MERCHANT_CONFIG_INVALID` 和 `MERCHANT_STORE_UNAVAILABLE`。对外隐藏租户与配置是否存在。需要读取配置却遇到超时、解密失败或非法版本时，终止本次调用，不尝试其他注册。保留 `OperationCanceledException`、`WebhookSignatureException`、`PaymentProtocolException` 和渠道异常的原有语义。仅配置读取可有限重试，网关不得自动重发结果不明的支付或退款。

**配置保护。** 宿主使用 `ChannelKey + SchemaVersion` 选择明确的配置类型，管理版本化密钥引用与解密。凭据、状态或产品变化均递增版本，变更记录与配置同事务提交。时钟委托由代码注入，限制自定义渠道地址和通知地址。采用显式工厂和源生成 JSON 元数据，禁止配置指定任意 CLR 类型。日志与失效消息仅记录必要标识和版本，不记录凭据、原始配置或完整回调。

## 6. 渠道差异与回调边界

本节描述 2.0.0 已实现的单绑定路径。当前源码另提供可显式启用的 Airwallex 订阅操作。订单级通知、远程订阅或多商户共享入口的使用方式见[Webhook 架构设计](webhook-architecture.md)和[兼容性评审](webhook-compatibility-review.md)。一份订阅覆盖多个账户的独立验签能力仍待评审。

统一网关的每个回调入口由服务端映射到唯一绑定。端点参数只能用于查找候选，验签前不信任正文中的租户、商户、账户或订单号。先限制请求体和访问频率，再按原始输入调用指定渠道验签。验签后核对账户、订单、金额、币种和事件归属。映射缺失、匹配多条或验签失败时停止处理，禁止遍历全部商户密钥试签。

| 渠道 | 必须保持的原有语义 | 统一网关的放行条件 |
| --- | --- | --- |
| [Airwallex](../src/GlobalPay.Providers.Airwallex/AirwallexPaymentProvider.cs) 与 [通知验证](../src/GlobalPay.Providers.Airwallex/AirwallexWebhooks.cs) | 实例独立缓存 Bearer Token。支付、查单、退款保持同一 `OnBehalfOfAccountId`。验签按 `WebhookAccountId ?? OnBehalfOfAccountId` 绑定订阅账户 | 首期试点仅允许绑定内已授权的固定账户或明确的自营账户，拒绝请求切换账户。启用回调时显式配置订阅身份、密钥和时间容差。退款通知走 `VerifyNotificationAsync`，未知通知不触发履约 |
| [MoMo](../src/GlobalPay.Providers.Momo/MomoPaymentProvider.cs) | IPN 验签后核对 `PartnerCode`。业务订单、`orderId`、`requestId` 与已确认的 `transId` 含义不同 | 每个注册绑定商户编号和 IPN 路径，退款使用原交易号与支付产品，不能将回调里的渠道订单号直接视为业务单号 |
| [ZaloPay](../src/GlobalPay.Providers.ZaloPay/ZaloPayPaymentProvider.cs) | 请求用 Key1，回调用 Key2 并核对 AppId。创建、退款和查询对日期及标识的要求不同 | 使用 `ResolveBindingAsync`、`PrepareZaloPayRefundAsync` 和 `QueryRefundAsync`。预留前生成和校验 ID，随预留一起持久化，退款受理保留 `Pending`，跨日仍用原 `m_refund_id` 查询 |

**密钥轮换。** 首期每个端点仅接受当前有效的验签配置。换密钥时要安排延迟通知的查单与人工复核。若渠道接入要求新旧签名重叠，应先完成同一注册内限定密钥版本及有效期的验签支持再迁移该商户。旧验签材料不能用于支付或退款，紧急撤销不得保留宽限期。

## 7. 当前实现与上线边界

[默认配置](../src/GlobalPay.Core/Merchants/PaymentConfiguration.cs)限制每个网关的配置缓存为 1,024 项，空闲回收时间为 15 分钟，最多并行加载 16 份配置，单次读取超时 10 秒。外部目录每页 100 项，单次最多 1,000 个候选。部分结果查询每批最多 4 个商户，累计最多 10,000 个支付方式。超过候选上限时缩小授权范围。严格聚合遇错停止，报告模式通过 `BindingFailures` 指明不完整的商户。

[单网关接口](../src/GlobalPay.Core/Abstractions/IPaymentGateway.cs)、[解析器](../src/GlobalPay.Core/Merchants/PaymentProviderResolver.cs)、[版本缓存](../src/GlobalPay.Core/Merchants/VersionedProviderCache.cs)和[作用域读取](../src/GlobalPay.Extensions.DependencyInjection/ScopedConfigurationStore.cs)已实现。首次发送前，网关要求 Airwallex 提供稳定请求号，ZaloPay 提供已预留的渠道订单号和退款请求号。MoMo 可从尝试号派生稳定的订单号。SDK 无法确认宿主是否已提交预留事务。

数据分区、授权、密钥管理、事务预留、事件分发与补偿调度由宿主负责。当前未内置远程消息总线、通用 ORM 或跨版本双密钥宽限策略。离线验证范围与生产放行条件见[影响与兼容性评审](payment-gateway-v2-impact.md)。
