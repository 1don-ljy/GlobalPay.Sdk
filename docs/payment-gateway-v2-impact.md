# 统一支付网关 | 现有架构影响与兼容性评审

**阅读范围**　开头的对照表说明 2.1 预览版。第 1 至 6 节保留从 `b209635` 的 1.x 契约迁到 2.0.0 的评审、基线实验与验收条件。历史测试数只适用于当时的提交。当前部署参见[单网关架构](dynamic-multi-merchant.md)和[迁移指南](../MIGRATION.md)。

## 2.1 预览版对已有 2.0 应用的影响

| 接入点 | 代码中的变化 | 升级时核对 |
| --- | --- | --- |
| 网关及自定义实现 | [网关接口](../src/GlobalPay.Core/Abstractions/IPaymentGateway.cs)保持 2.0 契约。按键准备与按选择提交由[扩展方法](../src/GlobalPay.Core/Merchants/PaymentPreparation.cs)实现 | 重新编译使用新方法的代码。目录和点查均从渠道的 `Describe` 投影准备规则 |
| 渠道能力发现 | [GetCapabilitiesAsync](../src/GlobalPay.Core/Gateway/PaymentCapabilities.cs) 按保存的绑定读取无密钥元数据，返回当前版本、状态和已启用操作 | 自定义网关按需实现可选接口。根据[迁移指南](../MIGRATION.md#接入渠道能力发现)按版本投影角色，执行时仍需鉴权 |
| 统一支付补查 | [FindPaymentAsync](../src/GlobalPay.Core/Gateway/PaymentLookup.cs) 通过可选网关和渠道能力工作，保留 `QueryPaymentAsync`。已移除预览版 Airwallex 专用补查 | 自定义装饰器要转发补查。按[迁移步骤](../MIGRATION.md#接入三渠道统一补查)区分缺少能力、空结果、待核对和错误 |
| 统一退款准备与冲突信息 | [PrepareRefundAsync](refund-recovery.md) 走可选接口，原提交和查退接口保持不变。两种已有渠道冲突异常增加共同接口 | 先持久化预留，再发送。超时和冲突不自动重发，原 ZaloPay 准备入口仍可用 |
| 未发送的预留 | 产品、关联字段、端点与订单明细参与条件校验。v4 包含非空白描述、非空元数据或渠道明细。v5 另固定登录账户 | 按[已预留条件测试](../tests/GlobalPay.UnitTests/ReservedChannelTermsTests.cs)检查旧数据。仅有查单字段时先对账 |
| Airwallex 原单恢复 | [按商户单号补查](airwallex-recovery.md)由渠道内部实现。支付结果与已验签事件提供实际返回的元数据 | 迁移登录身份列与沙箱地址，检查请求号冲突时暂停关联、查单与回调并发时仅入账一次 |
| 交易状态 | Airwallex 的实扣与订单金额分开。MoMo 授权可确认或取消，指令出站前互斥预留 | 仅在确认扣款成功后履约。按[多进程测试](../tests/GlobalPay.UnitTests/MomoDecisionProcessTests.cs)演练超时和重启 |
| 通知与退款 | Airwallex 拒绝建单通知地址，平台通知复核对象账户。MoMo 和 ZaloPay 查退区分无金额与显式异常金额 | 沿原绑定核对。发生协议冲突时保留额度和证据。参见[回调评审](webhook-compatibility-review.md) |
| 性能与可靠性 | [缓存](../src/GlobalPay.Core/Merchants/VersionedProviderCache.cs)按地址加锁、采样淘汰。支付方式聚合先检查目录再预筛选。默认 HTTP 传输限制正文大小 | 比较[不同工作负载](benchmarks/README.md)，按撤销时限选择配置有效期，覆盖[大响应及慢响应](../tests/GlobalPay.UnitTests/HttpResponseLimitTests.cs) |

[公开 API 审查](public-api-review.md)单独对比了前一预览版。[包验证脚本](../eng/Verify-Packages.ps1)默认以 `5ad9591` 作为 2.0 比较基线，逐包检查 API 和同主版本的已编译消费程序。目标程序集为 `net462`、`netstandard2.0` 和 `net8.0`。[运行时脚本](../eng/Verify-PackageRuntimes.ps1)另用同批包执行 .NET 6 和 .NET 10 宿主。真实商户沙箱和上线回退仍需单独演练。

---

## 1. 从 1.x 到 2.0 的影响

**对 SDK 核心和现有调用方影响较大，对支付协议影响较小。** 商户配置来源由宿主启动时决定。保留网关的类型名不能保证现有调用、第三方实现或已编译程序兼容。

| 使用方式 | 影响 | 迁移工作 |
| --- | --- | --- |
| 固定商户，显式键支付 | 中 | 启动时配置渠道的写法可保留。为商户补上确定的租户、环境和稳定身份，改用绑定提交。可在唯一授权范围内按键调用 `GetRegistrationAsync` |
| 数据库多商户 | 中至高 | 宿主实现按键读取元数据与按版本加载配置，提供授权和变更通知。应用不再循环构建所有实例 |
| 自动路由、聚合、自定义路由 | 高 | 候选从完整的进程内实例集改为授权目录中的描述符。宿主需要候选范围、分页与歧义处理 |
| 持有 Provider 或调用渠道专有 API | 高 | 改为受控操作。业务若依赖任意授权请求，必须先解决该能力的权限边界 |
| 已上线订单、退款、回调 | 高 | 原绑定持久化、历史数据核对、回调端点映射、去重及跨版本对账均不可省略 |
| 只依赖金额、币种或协议 DTO | 低 | 现有模型和精度规则保留。重新验证目标包依赖和编译结果 |

### 依赖链的变化

1.x 中，DI 和独立构建器都把完整实例集交给网关。即使业务方法返回 `Task`，网关仍先同步取得 Provider。2.0 的[组合入口](../src/GlobalPay.Extensions.DependencyInjection/GlobalPayServiceCollectionExtensions.cs)将固定来源、渠道工厂、受控操作和可选 Store 交给[同一个构建器](../src/GlobalPay.Core/Gateway/PaymentGatewayBuilder.cs)。网关按授权元数据选路，再按原绑定解析实例，运行中新增商户无需重建容器。

## 2. 逐项审查现有公共接口

1.x 的 `IPaymentGateway` 有 1 个属性和 12 个方法。下表将全部 13 项映射到[2.0 接口](../src/GlobalPay.Core/Abstractions/IPaymentGateway.cs)。方法名相同但参数从 `PaymentProviderKey` 改为 `PaymentBinding` 时，旧二进制仍需要原签名才能调用。

| 1.x 成员 | 2.0 替代方式 | 对现有调用方的影响 |
| --- | --- | --- |
| `RegisteredKeys` | `ListRegistrationsAsync(scope)` 读取一致分页 | 全量枚举调用改写。当前缓存键不代表全部商户 |
| `TryGetProvider` | `GetRegistrationAsync(scope, key)` | 不存在和越权统一为 `MERCHANT_NOT_FOUND`。禁用与存储故障另行处理 |
| `GetRequiredProvider` | 下沉到内部解析器 | 改为直接请求网关业务操作 |
| `GetProvider<T>` | 渠道扩展方法或通用能力操作 | 停止缓存实例。银行列表、退款查询等必须有等价入口 |
| `GetAvailablePaymentMethodsAsync` | 绑定 + 查询条件 | 调用前确认已授权绑定，保持方法、币种与限额过滤 |
| `GetAllAvailablePaymentMethodsAsync` | 显式范围内聚合，区分完整与部分结果 | 迁移全量遍历，限制并发与结果数。不得静默返回截断集合 |
| `ResolveProviderKey` | `ResolveBindingAsync` | 改为异步调用，保存选择结果中的绑定及产品 |
| `CreatePaymentAsync` | 原绑定 + 创建请求 | 改参，发送前核验状态和身份。禁止在失败时更换商户 |
| `CreatePaymentByRouteAsync` | 选择绑定 → 宿主预留 → 显式提交 | 将原来一次调用拆开，超时前已能恢复商户、产品及请求号 |
| `QueryPaymentAsync` | 原绑定 + 原始交易标识 | 从订单恢复，不依赖当前默认渠道。缺少渠道查询标识时进入对账 |
| `RefundAsync` | 原绑定 + 已预留的退款请求 | 保留幂等号和原单账户。是否支持退款查询按能力判断 |
| `VerifyAndParseWebhookAsync` | `VerifyNotificationAsync` | 调用方区分支付、退款和未知事件。仅处理支付的宿主可自行抛出 `NonPaymentWebhookException` |
| `DetectAndVerifyWebhookAsync` | 服务端按端点确定绑定后显式验签 | 通用回调地址需要分流或增加受信任映射。未知或多重匹配时拒绝处理 |

### 关联契约的迁移

- [IPaymentRouter 和默认路由](../src/GlobalPay.Core/Routing/DefaultPaymentRouter.cs)接收 `IReadOnlyCollection<PaymentProviderDescriptor>`。候选已按授权范围筛选。纯规则仍可同步执行，依赖具体 Provider 的路由器须重写，`UseRouter` 的组合方式保留。
- 原来的 `PaymentMethodAggregation` 扩展类已移除。`GetPaymentMethodsReportAsync` 成为网关成员，限定一个授权范围。[报告](../src/GlobalPay.Core/Gateway/PaymentMethodAggregation.cs)同时提供按键的 `Failures`、按完整绑定的 `BindingFailures` 与 `IsComplete`。
- [PaymentGatewayBuilder](../src/GlobalPay.Core/Gateway/PaymentGatewayBuilder.cs)保留固定来源的 `AddProvider` 和 `IPaymentGatewayBuilder`。`new PaymentGateway(providers, router)` 仍适合简单的固定来源。通过内置渠道扩展注册专有操作及工厂。自定义构建器要支持这一能力，须实现 [IPaymentRegistrationBuilder](../src/GlobalPay.Core/Abstractions/MerchantGateway.cs)。
- 第三方 `IPaymentProvider` 接入固定来源时需要准确声明 `ChannelKey` 和 `UseSandbox`。动态实现还须提供受信任的配置类型、`IPaymentProviderFactory` 和 `IPaymentMerchantIdentity`。自定义网关、模拟对象和装饰器需要逐项重写并编译。
- 旧式 DI 固定注册仍可能暴露 `IPaymentProvider`。显式绑定注册及动态工厂不会加入这一集合。业务端只依赖网关，禁用通过 DI 持有实例的处理路径，避免绕过注册身份和状态校验。

## 3. 五个包与宿主逐层影响

| 模块 | 影响 | 保留什么 | 2.0 变化 |
| --- | --- | --- | --- |
| [GlobalPay.Core](../src/GlobalPay.Core/Gateway/PaymentGateway.cs) | 高 | `Money`、币种与精度、渠道请求和结果、Provider 能力、共享 HTTP 与验签工具 | 网关改为异步解析，新增绑定、配置与工厂契约，拆出目录、路由选择、每次操作的状态检查及版本缓存 |
| [GlobalPay.Extensions.DependencyInjection](../src/GlobalPay.Extensions.DependencyInjection/GlobalPayServiceCollectionExtensions.cs) | 高 | `AddGlobalPay`、命名客户端、共享传输层 | 构建来源与工厂映射。外部 Store 每次读取独立作用域，网关单例不捕获 scoped 服务。`IEnumerable<IPaymentProvider>` 不能代表动态目录 |
| [Airwallex](../src/GlobalPay.Providers.Airwallex/AirwallexPaymentProvider.cs) | 中 | PaymentIntent、金额、实例内令牌与刷新锁、签名及通知解析 | 添加工厂及银行列表等受控扩展。区分固定收款主体、代收账户与订阅账户。换凭据替换实例，拒绝跨账户操作 |
| [MoMo](../src/GlobalPay.Providers.Momo/MomoPaymentProvider.cs) | 中 | VND、HMAC、IPN、产品代码和标识映射 | 绑定 PartnerCode 与回调地址，退款恢复原产品及已确认 transId |
| [ZaloPay](../src/GlobalPay.Providers.ZaloPay/ZaloPayPaymentProvider.cs) | 中至高 | AppId、Key1 / Key2、越南日期规则、跨日退款查询 | 通过网关完成建单与退款编号预生成、预校验、提交与查询。不得在切换后重新生成原请求号 |
| [宿主样例](../samples/Host/ZaloPayHost.cs) | 高 | 事务预留、事件去重、履约记录和补偿查询 | 移除构造函数中的长期 `_provider` 引用。原 `UseSandbox / key` 分区已加租户及注册身份。远程配置读取和渠道请求放在业务事务之外 |

SDK 继续以 `net462`、`netstandard2.0` 和 `net8.0` 为目标。保留 Core 不依赖渠道或 Microsoft.Extensions、渠道只依赖 Core、DI 不引用渠道的方向。静态、动态两种构建路径都要使用显式工厂和源生成序列化，避免靠反射扫描渠道或仅新运行时可用的默认接口实现维持兼容。

## 4. 证据与可复核实验

### 4.1 基线实际行为

在 .NET 8 上使用两个虚构 Airwallex 注册、独立测试密钥和本地签名事件完成 12 项断言，未连接真实渠道。下列步骤可复核影响决策的结果。

| 操作 | 基线实测 |
| --- | --- |
| 注册 A、B，修改原 A 的键和密钥，构建容器，再追加 C，分别从根容器和子作用域解析 | 网关是同一单例，仍只有 A、B。枚举有两项，单项为 B，未自动注册 `IAirwallexPaymentProvider` |
| 注册 `Shop` 和 ` SHOP `，首次解析网关 | 抛出 `ArgumentException`。数据库唯一约束也要遵守相同的键语义 |
| 按渠道路由 A、B，再显式指定 A | 仅按渠道有歧义，指定 A 成功 |
| 为 A 正确签名，两个注册均启用回调 | 自动识别报歧义，显式 A 成功，显式 B 验签失败 |
| 为 A 换密钥并另建网关，再用旧事件验证 | 新实例拒绝，先前保存的旧实例仍接受。只替换注册表无法收回已返回的引用 |
| 开启 `ValidateScopes`，在 `AddProvider((sp, transport) => …)` 中直接取 scoped Store | 即使从请求作用域解析网关，单例工厂仍从根容器解析，抛出 `InvalidOperationException` |

对应回归用例见 [MerchantRegistrationTests](../tests/GlobalPay.UnitTests/MerchantRegistrationTests.cs)、[RoutingTests](../tests/GlobalPay.UnitTests/RoutingTests.cs) 和 [AirwallexAccountTests](../tests/GlobalPay.UnitTests/AirwallexAccountTests.cs)。

### 4.2 旧程序为什么不能直接换 DLL

设计阶段用 `b209635` 的两份隔离 Core 副本做了最小改动实验。该实验只验证删除两个接口成员的影响，完整 2.0 对比见 4.3。

1. 用原版 Core 分别编译 `net462` 和 `net8.0` 调用程序。通过 `IPaymentGateway` 调用 `GetProvider<T>` 和 `ResolveProviderKey`。使用空网关时，两次调用均进入原有分派并得到预期的业务异常。
2. 仅在另一份副本的 `IPaymentGateway` 接口删去这两个声明，保留 `PaymentGateway` 类中的两个公开方法。编译修改后的 Core，分别比较 API、运行未经重新编译的旧程序、重新编译调用源码。

| 检查 | net462 | net8.0 |
| --- | --- | --- |
| ApiCompat 对比修改前后 Core | 2 项 `CP0002` | 2 项 `CP0002` |
| 仅替换 DLL，执行旧程序 | 两处 `MissingMethodException` | 两处 `MissingMethodException` |
| 旧调用源码引用修改后的 Core 重新编译 | 两处 `CS1061` | 两处 `CS1061` |

**结论。** 调用方引用的是接口成员，仅保留具体类方法无法修复旧程序。扩展方法适配可减少重新编译时的改动，不能补回已编译程序集依赖的接口成员。若某条发布线承诺兼容既有 DLL，须保留其原始类型、签名和分派语义，并继续执行旧程序换 DLL 测试。

### 4.3 2.0 已执行的检查

以下为 2.0 评审时的验证记录。[包验证脚本](../eng/Verify-Packages.ps1)当时从 Git 独立提取 `6fd5c4f`、`b209635` 和 `4c7b4c2`，分别构建早期 1.x、迁移前 1.x 与初始 2.x。当时的 2.0 源码作为候选版本。`b209635` 与架构设计提交 `f2890d4` 的 SDK 源码相同。

| 验证 | 本地结果 |
| --- | --- |
| 1.x 和 2.x 各自的兼容性 | 两条线分别执行五包 ApiCompat。各自的已编译消费者换用同一主版本的新 DLL，在 `net462`、`net8.0` 上执行通过 |
| 1.x → 2.0 | 三个目标框架各 43 项 Core 诊断，合计 129 项，与[逐成员差异清单](../eng/ApiChanges-2.0.txt)一致。其他四包没有 ApiCompat 破坏性诊断。跨主版本不承诺二进制兼容 |
| 源码迁移 | 当时的 2.0 消费程序（[现行版本](../tests/GlobalPay.PackageConsumer/Program.cs)）仅引用 NuGet 包，在三目标上编译，两个可执行目标实际运行固定与外部商户路径。双语 README 各 6 段示例均通过编译 |
| 网关与渠道 | 114 项单元及集成测试通过。覆盖同名键跨租户与环境、100 请求冷加载和单个取消、旧版本迟到、存储故障、分页不一致、部分失败、轮换与撤销，以及回调、订单与退款 |
| Windows x64 | [冒烟程序](../tests/GlobalPay.AotSmokeTest/Program.cs)在普通、全裁剪和 Native AOT 三种模式实际运行。覆盖 DI 和独立构建器、固定与动态商户、三渠道及凭据轮换 |

每个框架的 43 项由 1 个移除的聚合类型（`CP0001`）、28 个移除的旧签名（`CP0002`，网关接口和实现各 13 个，路由接口和实现各 1 个）以及 14 个新增的接口实现义务（`CP0006`，网关 13 个、路由 1 个）组成。检查会拒绝未列明或已不再发生的诊断。该对比覆盖二进制契约，无法证明业务语义兼容。

离线证据见[配置缓存并发测试](../tests/GlobalPay.UnitTests/VersionedProviderCacheTests.cs)、[Airwallex 账户隔离](../tests/GlobalPay.UnitTests/DynamicAirwallexTests.cs)、[两个网关实例共享 SQLite](../tests/GlobalPay.UnitTests/SqliteMerchantStoreTests.cs)和[历史订单与重启恢复](../tests/GlobalPay.UnitTests/HostLifecycleTests.cs)。渠道 HTTP 为模拟响应，两个节点为同一进程内的独立网关。真实商户沙箱、分布式部署、业务数据回填和生产回滚仍需在目标环境验证。

## 5. 迁移、运行和回滚

### 5.1 如何过渡

1. **维护 1.x 兼容性。** 在 1.x 维护线上保留旧网关、接口和已编译程序。先为所有活跃注册建立稳定 ID，对照 [MIGRATION.md](../MIGRATION.md) 清理订单、退款和渠道标识。新旧宿主可独立部署，业务层不长期并列注入两套网关。
2. **为新版本预留数据。** 先添加可空的绑定字段与映射记录，按租户、环境、原键、收款主体及生效时间核对历史归属。只有唯一且可审计的映射才自动补齐。键被复用、环境缺失或收款主体不明的旧单留在原处理路径或进入人工核对。
3. **按需在宿主适配旧键。** 对固定单租户、单环境且旧键稳定的调用，在完成授权与唯一性检查后可用扩展方法映射到新绑定。无法确定唯一商户时拒绝。禁止用同步阻塞包装数据库访问，也不提供返回真实 Provider 的兼容捷径。
4. **验证再切流。** 先只读比对候选、注册 ID、收款主体、环境和产品。核对一致后按租户和注册逐批切新单。原单按持久化绑定交给唯一的处理方。禁止同时向两个版本发起同一笔支付或退款。
5. **逐步退役旧处理路径。** 查单、退款和通知都能按原绑定恢复，未结算订单、待确认退款和回调积压已迁移或处理完，再停用旧进程。回收旧字段需另做数据迁移评审。

### 5.2 交易一致性与运行代价

| 风险 | 处理和观测 |
| --- | --- |
| 冷启动、版本查询、密钥服务变慢 | 固定来源仅做内存访问。外部来源默认新单选择和提交各核验一次，首次执行另加载目标版本。记录读取延迟、命中率、构造次数、超时和故障，按实际业务峰值压测 |
| 网络超时、取消、重复提交 | 首次外发前持久化稳定请求号和金额币种。未知结果保留预留并按原绑定对账，禁止生成另一笔请求或切换收款主体。Airwallex 只有请求号时不能当作 PaymentIntent ID |
| 并发退款、重复回调 | 原子预留可退额。只有明确未发送或已确认失败才按规则释放。验签并核对原单后，以租户、环境、注册 ID、事件 ID 去重。迁移前后共享去重约束和履约记录 |
| 配置错误或撤销延迟 | 观察各节点最低配置版本、失效传播延迟和待对账积压。固定来源需协调重建实例。紧急撤销必须覆盖仍在线的旧处理方，禁止回退到旧凭据 |
| 版本混装 | 协调升级 Core、DI 和实际使用的渠道包，检查 NuGet 依赖下限。保留 1.x 和 2.0 独立的部署单元，避免把不同主版本的同名接口混入同一依赖图 |

**回滚顺序。** 出现错绑、跨账户调用、撤销后仍发起新交易、重复履约或无法恢复原单时，立即停止受影响注册的新交易。暂停并核对在途请求。只向已验证归属和凭据有效的旧入口恢复新单。已由新版接收的订单保留其查单、退款与回调路径。配置回滚使用更高版本，保留绑定和去重数据。禁止直接回滚到无法识别新绑定的旧程序。

## 6. 放行条件

| 阶段 | 必须验证 | 阻止继续放量的情况 |
| --- | --- | --- |
| P0 契约验证 | 1.x 源码、已编译消费者、自定义网关和路由逐项评估。新主版本对 `b209635` 生成 API 差异，逐项审批预期变化。保留 1.x 的完整兼容性检查 | 有未解释的接口消失、无法迁移的调用或仅靠全局忽略错误通过检查 |
| P1 固定来源 | DI 和独立构建器复用同一解析逻辑。静态模式外部 Store 调用为 0。金额、签名、路由冲突、异常与回调归属保持可追溯 | 需要数据库才能启动固定商户，或固定模式依赖缓存枚举 |
| P2 Airwallex 试点 | 两租户、两环境、同名键、固定和数据库混合、同主体迁库、轮换与停用。错误绑定时渠道请求为 0。100 个同版本并发冷请求在单进程只构造一次，取消一名等待者不影响其余调用 | 串用账户或令牌、旧版本回填、重复构造、共享任务持有请求作用域 |
| P3 交易与渠道 | 两节点模拟 v7 迟到、v8 失效、丢通知和配置库故障。验证 MoMo IPN、ZaloPay 跨日退款、Airwallex 退款通知、重复回调与未知结果 | 超过声明停用时限、验签绕过、重复预留或重复履约 |
| P4 对外发布 | 路由候选分页一致性、聚合部分失败、渠道扩展、示例迁移、商户沙箱与回滚演练。三目标构建、单测、双语示例、消费程序、全裁剪和 Native AOT 实际执行新路径 | 只有静态冒烟通过、旧单无法恢复、关键扩展无替代或没有可行回滚路径 |

[验证工作流](../.github/workflows/verify.yml)分别检查跨主版本差异、迁移后的消费程序和同一主版本内的兼容性，并输出五个 NuGet 包。上线前应使用业务系统的实际授权、数据库和每个商户的沙箱配置完成验收，保留回滚和原单处理路径。
