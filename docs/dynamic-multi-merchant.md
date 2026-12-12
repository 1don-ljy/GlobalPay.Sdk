# 动态多商户能力升级 | 架构设计与兼容性评审

**评审结论 · 有条件通过设计，建议先做 Airwallex 显式选商户。** 评审基线为 `3874f1f`。本文是设计提案，当前版本仅支持固定注册集合。文中的动态接口、配置读取和失效机制尚未实现。

## 1. 如何选方案

数据库只是配置来源。决定是否升级的是**新增商户、停用和换密钥需要多久生效**，以及系统能否接受重启。

| 业务场景 | 启动时做什么 | 配置变更如何生效 | 建议 |
| --- | --- | --- | --- |
| 商户稳定，允许随发布更新 | 应用读取数据库，逐条调用 `AddAirwallex(options)` | 重新部署或重启，所有实例同步更新 | 现有版本即可，无须升级 SDK |
| 商户集较小，必须整体一致切换 | 宿主构建完整网关快照，共享传输层 | 校验完整新集合后原子替换网关引用 | 可行，但调用方必须每次取当前快照，已保存的 Provider 不会失效 |
| 商户持续增减，凭据独立轮换 | 注册一次配置读接口和每种渠道的工厂 | 按已授权的商户异步读取配置，按版本复用或替换实例 | **推荐的动态方案** |
| 运行中继续往已构建的 DI 容器追加注册，或每笔交易重建容器 | 重复组织依赖 | 已解析对象看不到新增注册，重建还会打断实例复用 | 不采用 |

**影响范围。** 保留五个包、原网关和渠道协议，静态用户无需迁移。新增动态调用路径涉及 Core、DI 和启用的渠道包，工作量中等。已上线系统的主要成本在宿主的订单归属、回调映射、配置变更传播和历史退款。把自动路由、聚合及全部强类型能力一并透明迁移会扩大改动，单独评审。

### 当前可用的多 Airwallex 注册

宿主在构建服务容器前异步读完配置，把每个商户映射成独立的 `AirwallexOptions`。示例沿用现有 README 的命名空间。必须给每行配置指定唯一的 `ProviderKey`，否则均使用默认键 `airwallex`。

```csharp
public static class FixedMerchants
{
    public static void Register(IServiceCollection services, IEnumerable<AirwallexOptions> rows)
    {
        var pay = services.AddGlobalPay();
        foreach (var row in rows)
            pay.AddAirwallex(row);
    }

    public static Task<PaymentResult> PayAsync(IPaymentGateway gateway,
        PaymentProviderKey authorizedKey, CreatePaymentRequest request, CancellationToken ct) =>
        gateway.CreatePaymentAsync(authorizedKey, request, ct);
}
```

启动检查时解析一次 `IPaymentGateway`，让重复键和无效配置尽早暴露。注入单个 `IPaymentProvider` 只会得到最后一项，无法表达本次订单的商户选择。

## 2. 现有代码给出的边界

| 代码证据 | 当前行为 | 对设计的约束 |
| --- | --- | --- |
| [DI 注册](../src/GlobalPay.Extensions.DependencyInjection/GlobalPayServiceCollectionExtensions.cs) | `AddProvider` 注册单例，首次解析网关时枚举 `IEnumerable<IPaymentProvider>`。传输层共享命名客户端工厂 | 禁止在单例工厂中直接解析请求级 DbContext。动态实例不进入这个枚举 |
| [网关接口](../src/GlobalPay.Core/Abstractions/IPaymentGateway.cs) 与 [实现及两类构建契约](../src/GlobalPay.Core/Gateway/PaymentGateway.cs) | `PaymentGateway` 是密封类，构造时建立固定字典。同步取实例，显式支付、查单、退款的异步方法也先同步查字典 | 给旧容器增加异步解析服务不会改变已有分派。避免在同步方法中阻塞等数据库或只返回缓存命中的键 |
| [注册键](../src/GlobalPay.Core/Primitives/PaymentProviderKey.cs)、[描述符](../src/GlobalPay.Core/Abstractions/IPaymentProvider.cs) | 键去首尾空格、转小写，按序号忽略大小写比较。`Descriptor.ProviderKey` 标识注册，`ChannelKey` 标识渠道 | `awx-hk` 与 `awx-sg` 可以同属 `airwallex`。`ProviderOptions.ProviderKey` 表示渠道，不能用它定位商户 |
| [默认路由](../src/GlobalPay.Core/Routing/DefaultPaymentRouter.cs)、[聚合报告](../src/GlobalPay.Core/Gateway/PaymentMethodAggregation.cs) | 路由依赖完整候选集，会拒绝同渠道多商户等歧义。报告逐个遍历 `RegisteredKeys` | 缓存内容不能充当商户目录，否则冷启动、预热顺序和淘汰都会影响结果 |
| [交易标识](../src/GlobalPay.Core/Models/TransactionIdentifiers.cs)、[宿主样例](../samples/Host/ZaloPayHost.cs) | `PaymentIdentifiers.ValidateFor` 只检查注册键和可选业务单号。样例在构造时保存渠道实例，按沙箱标志和键分区 | 宿主要额外保存租户与不可变注册身份。动态流程不得长期持有 Provider |

### 本次离线复核

在 .NET 8 上使用两个虚构 Airwallex 注册、独立测试密钥和本地签名事件完成 12 项断言，未连接真实渠道。下列步骤可复核影响决策的结果。

| 操作 | 基线实测 |
| --- | --- |
| 注册 A、B，修改原 A 的键和密钥，构建容器，再追加 C，分别从根容器和子作用域解析 | 网关是同一单例，仍只有 A、B。枚举有两项，单项为 B，未自动注册 `IAirwallexPaymentProvider` |
| 注册 `Shop` 和 ` SHOP `，首次解析网关 | 抛出 `ArgumentException`。数据库唯一约束也要遵守相同的键语义 |
| 按渠道路由 A、B，再显式指定 A | 仅按渠道有歧义，指定 A 成功 |
| 为 A 正确签名，两个注册均启用回调 | 自动识别报歧义，显式 A 成功，显式 B 验签失败 |
| 为 A 换密钥并另建网关，再用旧事件验证 | 新实例拒绝，先前保存的旧实例仍接受。只替换注册表无法收回已返回的引用 |
| 开启 `ValidateScopes`，在 `AddProvider((sp, transport) => …)` 中直接取 scoped Store | 即使从请求作用域解析网关，单例工厂仍从根容器解析，抛出 `InvalidOperationException` |

另见已有回归用例 [MerchantRegistrationTests](../tests/GlobalPay.UnitTests/MerchantRegistrationTests.cs) 与 [AirwallexAccountTests](../tests/GlobalPay.UnitTests/AirwallexAccountTests.cs)。这些结果说明当前实现的行为，动态路径仍需独立验收。

## 3. 推荐架构与调用方式

**保留 `IPaymentGateway` 的全部语义，新增可选的 `IMerchantPaymentGateway`。** 只有采用动态商户的调用点改用新接口。即使旧方法名带 `Async`，原有 `gateway.CreatePaymentAsync(key, …)` 也不会自动发现数据库商户。这样调用方从类型上就能判断一次操作是否可能访问配置库。

```mermaid
flowchart TD
    H["宿主校验租户与订单归属"] -->|固定注册| S["IPaymentGateway"]
    H -->|动态绑定| D["IMerchantPaymentGateway"]
    S --> P["静态 Provider 集合"]
    D --> R["异步解析与状态检查"]
    R -->|核对版本和状态| L["宿主 Store · 独立 DI 作用域"]
    R -->|身份与状态通过| C["按商户和版本查找实例"]
    C -->|未命中| B["按指定版本加载配置与密钥"]
    B --> F["渠道工厂"]
    F -->|校验后发布| C
    C -->|仅本次操作持有| M["动态 Provider"]
    P --> T["共享 IPaymentHttpTransport"]
    M --> T
```

### 调用方示例 · 提案伪代码，当前包不可编译

```csharp
// 启动时只注册一次。MerchantDb 和 DbPaymentStore 由应用提供。
services.AddScoped<IPaymentConfigurationStore>(sp =>
    new DbPaymentStore(sp.GetRequiredService<MerchantDb>()));

services.AddGlobalPay()
    .AddAirwallex(fixedOptions)                // 可选，保留旧商户
    .AddDynamicMerchants(d => d.AddDynamicAirwallex());

// 订单服务注入 IMerchantPaymentGateway merchants。
// 先按已授权的租户、环境和尝试号检查原记录，重试不依赖当前默认商户。
var saved = await orders.FindAuthorizedAttemptAsync(tenantId, environment, request, ct);
if (saved != null)
    return await orders.ReconcileAsync(saved, ct);

// 仅为全新尝试选择商户。authorizedKey 来自服务端授权结果。
var address = new MerchantAddress(tenantId, environment, authorizedKey);
var binding = await merchants.ResolveBindingAsync(address, ct);
var attempt = await orders.ReserveAsync(binding, request, ct);
if (attempt.IsNew)
    return await merchants.CreatePaymentAsync(attempt.Binding, attempt.Request, ct);

// 并发预留时另一请求先写入，按已保存的原绑定查单或对账。
return await orders.ReconcileAsync(attempt, ct);
```

假设租户 T 在生产环境有 `awx-hk` 与 `awx-sg` 两个 Airwallex 商户。启用一次 `AddDynamicAirwallex()` 即可。建单时选择香港商户，后来默认商户改为新加坡，查单、退款及回调仍从原记录恢复香港绑定。新增第三个商户只写配置、授权和回调映射，无须追加 DI 注册。

### 分层与生命周期

| 位置 | 建议新增的职责 | 生命周期及边界 |
| --- | --- | --- |
| GlobalPay.Core | `MerchantAddress`、`MerchantBinding`、`IMerchantPaymentGateway`、`IPaymentConfigurationStore`、`IPaymentProviderFactory` 和动态工厂注册契约 | 只依赖 Core 的类型。解析、并发控制和实例缓存为内部实现，保留现有所有接口 |
| GlobalPay.Extensions.DependencyInjection | `AddDynamicMerchants` 组合动态网关、加载器、工厂和现有传输层 | 网关和进程缓存为单例，商户上下文显式传递。通过 `IServiceScopeFactory` 为每次 Store 访问建立独立作用域，读取和映射完成后释放 |
| 三个渠道包 | 在 Core 定义的独立接口 `IMerchantProviderBuilder` 上提供 `AddDynamicAirwallex`、`AddDynamicMomo`、`AddDynamicZaloPay`，按阶段交付 | 每渠道一个无状态工厂，显式构造原 Provider，沿用配置快照和校验。工厂不引用 DI 包，DI 包不引用任何渠道 |
| 业务系统 | 实现 Store、管理数据库与密钥、授权、订单、回调映射、失效事件和对账 | Store 可用 scoped DbContext。共享任务不得捕获请求作用域、用户上下文或请求的取消令牌 |

**注册契约。** 保留 `AddAirwallex(options)` 与配置委托重载。采用单独的 `AddDynamic…` 名称，避免空参数默认值及扩展方法重载产生歧义。每个容器仅启用一次动态模块，重复工厂、缺少 Store 或没有工厂在动态网关启动检查时报错。只检查依赖和注册映射，按需校验商户行，不全表加载。独立 `PaymentGatewayBuilder` 继续支持固定注册，首期动态组合仅提供 DI 入口。

**动态契约。** 下表列出拟议接口，所有异步方法接受 `CancellationToken`。业务系统可以持久化绑定，无法从动态网关取得可长期复用的 Provider。

| 契约 | 输入与结果 | 关键约束 |
| --- | --- | --- |
| `IMerchantPaymentGateway.ResolveBindingAsync` | `MerchantAddress → MerchantBinding` | 供新支付选定商户，只查元数据。返回无密钥的绑定及选定版本，版本仅用于审计，不参与身份相等判断 |
| `CreatePaymentAsync / QueryPaymentAsync / RefundAsync` | 原绑定 + 现有请求 → 现有结果 | 每次重新检查注册身份、状态和请求中的原交易标识，调用对应能力，禁止失败后换商户 |
| `VerifyNotificationAsync` | 端点绑定 + `WebhookRawContext → WebhookNotification` | 复用 [通知类型](../src/GlobalPay.Core/Models/WebhookNotification.cs)。支持 `IWebhookNotificationProvider` 时保留退款和未知事件，其余支付回调包装为 `PaymentNotification` |
| `IPaymentConfigurationStore.GetRevisionAsync` | 地址 → 绑定、状态与版本，或不存在 | 一次读取无密钥的元数据，区分记录不存在和存储故障。撤销无需解密 |
| `IPaymentConfigurationStore.LoadAsync` | 绑定 + 预期版本 → 该版本的不可变配置快照 | 只在缺少匹配实例时调用。按身份和版本条件读取，检测到并发修改就放弃构造并重新核验。禁止把新密钥标成旧版本 |
| `IPaymentProviderFactory.Create` | 已解析的渠道配置 + 共享传输层 → `IPaymentProvider` | 按 `ChannelKey` 选择工厂，核对返回的注册键、描述符、渠道及环境。失败不发布 |
| `IMerchantCacheInvalidator.Invalidate` | 地址 + 最低版本 | 宿主变更订阅者调用，只处理本进程失效，不承担配置写入或跨节点广播 |

把原设想的 `IPaymentProviderResolver` 留在实现内部。暂不公开 `GetProviderAsync<T>` 和通用管理器。长期持有的实例可越过后续停用检查，[Airwallex 强类型接口](../src/GlobalPay.Providers.Airwallex/IAirwallexPaymentProvider.cs) 还提供任意授权请求。需要的强类型能力逐项提供受相同检查约束的操作。

## 4. 商户数据与订单归属

以下为宿主的逻辑数据模型。SDK 不依赖 ORM，不创建业务表，也不要求部署 Redis 或消息中间件。

| 对象 | 最少保存的字段 | 约束 |
| --- | --- | --- |
| `MerchantAddress` | `TenantId`、`Environment`、`ProviderKey` | 三元组唯一。环境显式对应 `UseSandbox`。租户来自服务端授权上下文，数据库与缓存使用相同的标准化键。拒绝空键和标准化冲突 |
| `MerchantBinding` | 地址、不可复用的 `RegistrationId`、`ChannelKey`、渠道商户身份、固定代收账户（如有） | 绑定形成后不能把同一键改指别的商户、渠道或环境。更换收款主体创建新注册，原注册按状态处理历史操作 |
| 商户配置 | 绑定、递增 `Revision`、状态、配置结构版本、渠道设置、版本化密钥引用、更新时间 | 凭据、产品、状态变动均递增版本。写入校验预期版本，同事务记变更事件。删除保留撤销记录，回退配置也发布更高版本 |
| 支付尝试与退款 | `Static / Dynamic`、原绑定、选定版本、尝试号、业务单号、渠道请求号与订单号、已确认交易号、原金额币种、退款号和退款请求号 | 业务唯一键包含租户与环境，渠道标识按注册分区。版本用于审计，同一绑定允许使用轮换后的有效凭据 |
| 回调映射与去重 | 服务端端点标识 → 原绑定，事件唯一键为租户、环境、注册 ID、事件 ID | 映射必须唯一。签名验证及订单核对后才记录去重，履约与状态落库使用宿主事务 |

**新支付。** 宿主确认用户有权使用该商户，先选定绑定和稳定请求号，再原子预留支付尝试，提交事务后调用渠道。同一次尝试若重复提交，先核对原绑定、金额和请求号。发生超时按原记录查单或对账。Airwallex 未取得 PaymentIntent ID 时不能把请求号当作 Intent ID 查单。

**后续操作。** 从订单读取原绑定并校验当前租户，拒绝调用方覆盖账户或改用当前默认商户。查不到原配置、身份改变或凭据失效时暂停该笔操作，进入对账。支付与退款状态分别维护，退款前原子预留可退额。只有明确未发送或确认失败才按业务规则释放预留，发送结果不明时保留预留并对账。SDK 无法仅凭 `PaymentResult.ProviderKey` 还原租户和环境。

**配置映射。** 宿主按 `ChannelKey + SchemaVersion` 加载允许的强类型配置，读取密钥后交给对应工厂。工厂按地址设置注册键与环境，校验商户身份和选项，拒绝不受信任的 `CustomBaseUrl`、回调地址及身份覆盖。数据库只保存密钥引用或密文。时钟委托等运行时对象由代码提供。JSON 使用源生成的 `JsonSerializerContext` 和 `JsonTypeInfo<T>`，禁止数据库指定 CLR 类型。日志、事件和异常不携带完整配置、令牌、原始回调或密钥。

## 5. 配置读取、轮换与停用

### 每次请求是否查库

**首期建议每次操作核验当前版本，按版本缓存 Provider。** 宿主 Store 可直接查配置库的元数据。同版本实例命中时只读身份、状态、版本，复用现有配置和仍有效的 Airwallex 令牌。新支付的绑定选择与提交是两次独立检查，默认策略下，提交校验开始前已生效的停用会阻止创建。冷启动时只加载所选商户。

| 读取策略 | 热路径成本 | 变更可见性与适用条件 |
| --- | --- | --- |
| 逐次校验，建议默认 | 每次操作一次权威元数据读取，同版本复用实例 | 校验开始前已提交的变更必须可见。要求 Store 提供相应读一致性，不能依赖可能落后的副本 |
| 限时缓存，显式选择 | 有效期内可免读库，过期或失效后重新校验 | 仅适用于允许短暂旧配置的业务。宿主明确最长可接受延迟 `T`，按读取开始时间设置绝对过期，命中不续期。收到事件立即失效，丢失事件靠到期补查 |

若要求停用后所有节点立即拒绝新操作，选逐次校验并使用权威读源。两种策略均无法撤销已经发往渠道的请求。严格限制外发时，宿主还要在切换时暂停受理、等待在途请求结束并核对结果。如无法满足允许的停用延迟，禁止启用限时缓存。

### 缓存与并发约束

1. **先检查归属。** 宿主在每次调用前授权。以完整地址定位缓存槽，条目保存不可变绑定、版本、状态与 Provider。每次操作校验预期绑定。缓存命中也执行状态检查。
2. **按地址合并加载。** 同一地址、版本的一批并发冷请求只执行一次 `LoadAsync` 和一次工厂构造。逐次校验模式下，晚到操作独立核验版本，不能直接沿用早先开始的读。不同商户可并行，设置全局加载并发上限。共享加载独立超时，单个等待者取消只结束自己的等待。
3. **防止旧读覆盖。** 失效消息携带地址和最低版本。每个槽记录代次与已知最低版本，新读到的版本和失效通知都只能提高下限。只有代次未变且返回版本不低于下限时才能发布或续期。读取 v7 途中收到 v8 时，丢弃迟到的 v7 并重新读取，忽略重复或乱序的旧通知。无法读取足够新的版本时拒绝操作。
4. **按版本替换。** 原子发布新实例，停止向后来请求分配旧实例。已取得实例的操作用完后释放引用，旧实例退出缓存。不得修改共享 `Options`、跨商户复用认证令牌或销毁共享传输层。Airwallex 实例内部缓存的令牌随实例一起换代。
5. **限制缓存和并发规模。** 配置最大条目数、闲置回收、加载超时与并发上限。回收缓存槽时隔离旧任务，防止回填。无在途任务后释放锁和版本记录，下一次冷读必须走权威源。首期不缓存缺失记录。失败任务清除后允许后续请求重新加载，未通过校验不得用旧实例兜底。

### 商户状态与失败处理

| 状态 | 新支付 | 原单查单、退款与退款查询 | 绑定回调 |
| --- | --- | --- | --- |
| `Active` | 允许 | 按渠道能力和授权允许 | 启用时验签 |
| `Draining` 停止新收款 | 拒绝，含预留后尚未提交的创建 | 只允许核对过原绑定的存量订单 | 允许验签与核对原单 |
| `Revoked` 紧急撤销 | 拒绝 | 拒绝使用该凭据，转人工或受控对账 | 禁止继续采用被撤销密钥，隔离待核对 |

建议以 `GlobalPayException.ProviderErrorCode` 区分 `MERCHANT_NOT_FOUND`、`MERCHANT_DISABLED`、`MERCHANT_BINDING_MISMATCH`、`MERCHANT_CONFIG_INVALID` 和 `MERCHANT_STORE_UNAVAILABLE`。对外隐藏租户与配置是否存在。需要读取配置却遇到超时、解密失败或非法版本时，终止本次调用，不尝试其他注册。保留 `OperationCanceledException`、`WebhookSignatureException`、`PaymentProtocolException` 和渠道异常的原有语义。仅配置读取可有限重试，网关不得自动重发结果不明的支付或退款。

## 6. 渠道差异与回调边界

首期每个动态回调入口由服务端映射到唯一绑定。端点参数只能用于查找候选，验签前不信任正文中的租户、商户、账户或订单号。先限制请求体和访问频率，再按原始输入调用指定渠道验签。验签后核对账户、订单、金额、币种和事件归属。映射缺失、匹配多条或验签失败时停止处理，禁止遍历全部商户密钥试签。

| 渠道 | 必须保持的原有语义 | 动态接入的放行条件 |
| --- | --- | --- |
| [Airwallex](../src/GlobalPay.Providers.Airwallex/AirwallexPaymentProvider.cs) 与 [通知验证](../src/GlobalPay.Providers.Airwallex/AirwallexWebhooks.cs) | 实例独立缓存 Bearer Token。支付、查单、退款保持同一 `OnBehalfOfAccountId`。验签按 `WebhookAccountId ?? OnBehalfOfAccountId` 绑定订阅账户 | 首期仅允许绑定内已授权的固定账户或明确的自营账户，拒绝请求切换账户。启用回调时显式配置订阅身份、密钥和时间容差。退款通知走 `VerifyNotificationAsync`，未知通知不触发履约 |
| [MoMo](../src/GlobalPay.Providers.Momo/MomoPaymentProvider.cs) | IPN 验签后核对 `PartnerCode`。业务订单、`orderId`、`requestId` 与已确认的 `transId` 含义不同 | 每个注册绑定商户编号和 IPN 路径，退款使用原交易号与支付产品，不能将回调里的渠道订单号直接视为业务单号 |
| [ZaloPay](../src/GlobalPay.Providers.ZaloPay/ZaloPayPaymentProvider.cs) | 请求用 Key1，回调用 Key2 并核对 AppId。创建、退款和查询对日期及标识的要求不同 | 先提供受控的 `GenerateOrderId`、`GenerateRefundRequestId`、`ValidateRefundRequest` 对应异步操作及 `IRefundQueryProvider` 查询入口。预留前生成、校验并保存 ID，退款受理保留 `Pending`，跨日仍用原 `m_refund_id` 查询 |

**密钥轮换。** 首期每个端点仅接受当前有效的验签配置。换密钥时要安排延迟通知的查单与人工复核。若渠道接入要求新旧签名重叠，应先完成同一注册内限定密钥版本及有效期的验签支持再迁移该商户。旧验签材料不能用于支付或退款，紧急撤销不得保留宽限期。

## 7. 兼容性评审

以下为按提案实施后的兼容性目标。风险等级反映该路径发生错误时的影响。

| 评审面 | 设计决定与迁移影响 | 风险 |
| --- | --- | --- |
| 公共 API、第三方实现 | `IPaymentGateway`、`IPaymentGatewayBuilder`、`IPaymentRouter`、`IPaymentProvider` 不增必实现成员，不改构造器、请求记录必填项、默认值或旧扩展签名。第三方实现无需加入动态体系 | 低 |
| 静态调用与混合部署 | 旧网关只识别静态注册，动态网关只查 Store。两个空间同名也不相互回退。宿主保存来源，跨模式重复配置同一收款主体时须统一停用控制，防止旧入口绕过撤销 | 高 |
| 路由、枚举与支付方式 | `RegisteredKeys`、同步取实例、自动路由、自动嗅探、全量聚合及部分失败报告仍只看完整静态集合。旧逻辑若依赖看到全部商户，暂留静态 | 中 |
| 扩展能力 | 固定商户保留 `GetProvider<T>`。动态首期不开放任意授权请求、银行列表、跨商户聚合或请求级切换代收账户。依赖这些能力的商户在对应功能完成前不迁移 | 中 |
| 多租户和历史数据 | 原结果模型不包含完整租户、环境和绑定。只有注册键的旧单继续走原入口，不能无依据补绑。跨租户同名键、撤销及换主体必须隔离 | 高 |
| 凭据、回调、并发 | 冷加载可能引入 DB 与密钥服务延迟，单例捕获作用域、版本倒退和回调选错商户均阻断上线 | 高 |
| 包与运行时 | 五包依赖方向、`net462`、`netstandard2.0`、`net8.0` 不变。保持显式工厂和源生成序列化，避免依赖某一运行时独有的 DI、取消等待或缓存 API。动态用户协调升级 Core、DI 和实际启用的渠道包 | 中 |

**暂缓动态自动路由。** 后续单独引入按租户、环境和授权范围查询的描述符目录。使用完整的一致性候选快照，沿用产品、金额、币种和歧义校验，选定后重新校验绑定并持久化。现有 `IPaymentRouter` 接收实际 Provider 集合，自定义路由器不会自动适配元数据目录。聚合另行定义分页、并发上限与部分失败语义。

## 8. 验收与发布

### 本次已验证的基线

- Release 构建覆盖三个目标框架，零警告、零错误。现有 88 个单元测试全部通过。中英文 README 各 5 段示例和第 1 节的现版注册示例均编译通过。第 3 节为提案伪代码。
- 以 `3874f1f` 的 SDK 源码执行 [Verify-Packages.ps1](../eng/Verify-Packages.ps1)，与 `6fd5c4f` 比较，五个包的 API 检查通过。旧版和当前消费程序在 .NET Framework 4.6.2 目标及 .NET 8 运行通过，旧程序替换为当前 SDK 的 DLL 后未经重新编译也通过。
- 当前 win-x64 普通、全裁剪与 Native AOT 三种模式均已发布并实际执行通过。验证范围为[已有冒烟程序](../tests/GlobalPay.AotSmokeTest/Program.cs)。本次没有动态实现、真实数据库接入或商户沙箱交易。

### 实施后的阻断用例

| 编号 | 操作 | 必须观察到的结果 |
| --- | --- | --- |
| C1 静态回归 | 保留全部现有测试、两种构建方式和自定义网关、构建器、路由器。新旧接口混合启用 | 未启用动态能力时配置读取次数为 0。静态注册、返回值、异常、路由和回调行为保持原样 |
| C2 隔离 | 两个租户与两个环境使用相同键。伪造账户，变更绑定，注入同名静态键 | 每次只访问正确注册，错绑或越权时渠道请求为 0，动态失败不回退静态 |
| C3 并发 | 同版本同地址并发 100 次冷加载，取消一个等待者，同时访问另一商户。模拟超时后恢复 | 单进程同版本一次 `LoadAsync`、一次构造，取消不影响其他请求。不同商户独立推进，作用域释放且无故障任务残留 |
| C4 变更 | v7 读取途中提交 v8，延迟 v7 返回，重复通知、丢通知、缓存淘汰、两节点停用、读库故障 | 无旧版本回填及旧令牌复用。逐次校验拒绝已停用商户，限时模式在 `T` 内停止复用旧配置。过期且无法校验时不向渠道发送请求 |
| C5 交易 | 选完商户后停收、超时重试、默认商户变更、退款与回调并发、重放和错误订阅账户 | 原绑定和请求号保持一致，无重复收款、退款预留或履约。撤销后禁止使用原凭据。渠道差异逐项覆盖第 6 节 |
| C6 交付 | 三目标 Release 构建、单元测试、双语示例，执行 `./eng/Verify-Packages.ps1 -Baseline 3874f1f`，增加动态消费与裁剪、Native AOT 用例 | 零构建告警和错误，旧程序换 DLL 运行通过。新程序实际执行 Store、渠道工厂、版本切换及回调，不能只验证静态入口 |

### 分期、观测与回滚

1. **准备。** 宿主补充可空的绑定和来源字段，核对历史键冲突、回调映射、停用时限、凭据轮换和对账预案。只读比对新旧商户身份与环境，禁止双发支付、退款或重复履约。
2. **首期。** 实现 Core 与 DI 扩展、Airwallex 工厂及显式支付、查单、退款、通知。通过 C1–C6 及商户沙箱验证后，按租户和注册键灰度新订单。未迁移订单继续原路径。
3. **扩展。** MoMo、ZaloPay 分别完成第 6 节的能力和回归后开放。动态目录、路由、聚合及额外强类型能力另行评审。
4. **观测。** 记录配置读取延迟、实例命中率、加载失败、版本落后、停用传播延迟、验签失败和待对账积压。指标按渠道、环境和结果分类，不以每个商户作为指标标签。审计记录使用受控绑定标识、实际版本和关联号。
5. **回滚。** 发现错绑、撤销后仍发起新请求或重复履约，立即暂停受影响商户的新交易。只对已验证的固定注册恢复新单入口。动态存量单保留原解析、回调和对账能力直到结清。配置回滚用更高版本，禁止把已撤销密钥重新发布。动态历史单尚未迁移或结清时，不能直接降级到只认识静态键的二进制。
