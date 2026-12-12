# 统一支付网关 | 现有架构影响与兼容性评审

**评审基线为 `b209635`。建议通过[单网关架构设计](dynamic-multi-merchant.md)进入原型验证，按破坏性主版本规划。** 本次只交付设计和评审，现有生产代码及包契约未变。文中“现版”表示仓库基线，“2.0”表示拟议目标。

## 1. 影响有多大

**对 SDK 核心和现有调用方影响较大，对支付协议影响较小。** 目标是把商户配置来源从业务调用中移除。保留网关的类型名不能保证现有调用、第三方实现或已编译程序兼容。

| 使用方式 | 影响 | 迁移工作 |
| --- | --- | --- |
| 固定商户，显式键支付 | 中 | 启动时配置渠道的写法可保留。为商户补上确定的租户、环境和稳定身份，改用绑定提交。单一范围有条件提供旧键适配 |
| 数据库多商户 | 中至高 | 宿主实现按键读取元数据与按版本加载配置，提供授权和变更通知。应用不再循环构建所有实例 |
| 自动路由、聚合、自定义路由 | 高 | 候选从完整的进程内实例集改为授权目录中的描述符。宿主需要候选范围、分页与歧义处理 |
| 持有 Provider 或调用渠道专有 API | 高 | 改为受控操作。业务若依赖任意授权请求，必须先解决该能力的权限边界 |
| 已上线订单、退款、回调 | 高 | 原绑定持久化、历史数据核对、回调端点映射、去重及跨版本对账均不可省略 |
| 只依赖金额、币种或协议 DTO | 低 | 计划复用模型与精度规则。重新验证目标包依赖和编译结果 |

### 当前依赖链

现版 [DI 入口](../src/GlobalPay.Extensions.DependencyInjection/GlobalPayServiceCollectionExtensions.cs) 把每个 Provider 注册为单例。首次解析网关时枚举所有实例并调用 [PaymentGateway 构造函数](../src/GlobalPay.Core/Gateway/PaymentGateway.cs)。独立构建器在 `Build()` 时生成相同的固定字典。即使支付方法返回 `Task`，也先同步调用 `GetRequiredProvider`。

因此只在 DI 中注册一个解析器仍无法改变分派。把字典改成并发字典也无法表达租户范围、完整路由候选、旧订单归属及失效后仍被持有的实例。改造应落在网关内部的选择与执行边界。

## 2. 逐项审查现有公共接口

[IPaymentGateway](../src/GlobalPay.Core/Abstractions/IPaymentGateway.cs) 有 1 个属性和 12 个方法。下表覆盖全部 13 项。方法名相同但参数从 `PaymentProviderKey` 改为 `PaymentBinding` 时，旧二进制仍需要原签名才能调用。

| 现有成员 | 2.0 目标 | 对现有调用方的影响 |
| --- | --- | --- |
| `RegisteredKeys` | 改为授权目录分页查询 | 全量枚举调用改写。当前缓存键不代表全部商户 |
| `TryGetProvider` | 按地址异步查询无密钥元数据 | 明确区分不存在、无权、禁用和存储故障，不能把故障当成缺失 |
| `GetRequiredProvider` | 下沉到内部解析器 | 改为直接请求网关业务操作 |
| `GetProvider<T>` | 渠道扩展方法或通用能力操作 | 停止缓存实例。银行列表、退款查询等必须有等价入口 |
| `GetAvailablePaymentMethodsAsync` | 绑定 + 查询条件 | 调用前确认已授权绑定，保持方法、币种与限额过滤 |
| `GetAllAvailablePaymentMethodsAsync` | 显式范围内聚合，区分完整与部分结果 | 迁移全量遍历，限制并发与结果数。不得静默返回截断集合 |
| `ResolveProviderKey` | `ResolveBindingAsync` | 改为异步调用，保存选择结果中的绑定及产品 |
| `CreatePaymentAsync` | 原绑定 + 创建请求 | 改参，发送前核验状态和身份。禁止在失败时更换商户 |
| `CreatePaymentByRouteAsync` | 选择绑定 → 宿主预留 → 显式提交 | 将原来一次调用拆开，超时前已能恢复商户、产品及请求号 |
| `QueryPaymentAsync` | 原绑定 + 原始交易标识 | 从订单恢复，不依赖当前默认渠道。缺少渠道查询标识时进入对账 |
| `RefundAsync` | 原绑定 + 已预留的退款请求 | 保留幂等号和原单账户。是否支持退款查询按能力判断 |
| `VerifyAndParseWebhookAsync` | `VerifyNotificationAsync`，支付事件可提供窄适配 | 调用方区分支付、退款和未知事件。支付专用适配维持 `NonPaymentWebhookException` |
| `DetectAndVerifyWebhookAsync` | 服务端按端点确定绑定后显式验签 | 通用回调地址需要分流或增加受信任映射。未知或多重匹配时拒绝处理 |

### 直接依赖上述成员的契约

- [IPaymentRouter 与默认路由](../src/GlobalPay.Core/Routing/DefaultPaymentRouter.cs) 当前接收 `IReadOnlyCollection<IPaymentProvider>`。新契约以带注册身份的无密钥描述符为输入。读取候选异步，纯规则选择仍可同步。仅依赖描述符的路由器可移植，依赖具体 Provider 的实现须重写。`UseRouter` 也要同步升级。
- [支付方式聚合扩展](../src/GlobalPay.Core/Gateway/PaymentMethodAggregation.cs) 的 `GetPaymentMethodsReportAsync` 在接口之外，依赖 `RegisteredKeys` 和 `GetRequiredProvider`。当前失败字典只按注册键索引，跨租户聚合会丢失归属。将结果限定到一个授权范围或携带完整绑定。
- [PaymentGatewayBuilder 和 IPaymentGatewayBuilder](../src/GlobalPay.Core/Gateway/PaymentGateway.cs) 当前只接受创建实例的静态工厂。保留 `AddProvider` 作为固定来源接入点，显式提供地址和稳定身份。通过独立的工厂注册能力支持无参渠道扩展，旧自定义构建器不自动具备该能力。直接调用 `new PaymentGateway(providers, router)` 的代码需要固定来源适配或改用构建器。
- 现有第三方 `IPaymentProvider` 实现可继续通过固定入口执行原协议。要支持动态来源，需提供配置映射、渠道标识、环境及工厂。对自定义网关实现、模拟对象和装饰器，修改 `IPaymentGateway` 的抽象成员会要求重新实现和编译。

## 3. 五个包与宿主逐层影响

| 模块 | 影响 | 保留什么 | 需要改动什么 |
| --- | --- | --- | --- |
| [GlobalPay.Core](../src/GlobalPay.Core/Gateway/PaymentGateway.cs) | 高 | `Money`、币种与精度、渠道请求和结果、Provider 能力、共享 HTTP 与验签工具 | 网关改为异步解析，新增绑定、配置与工厂契约，拆出目录、路由选择、每次操作的状态检查及版本缓存 |
| [GlobalPay.Extensions.DependencyInjection](../src/GlobalPay.Extensions.DependencyInjection/GlobalPayServiceCollectionExtensions.cs) | 高 | `AddGlobalPay`、命名客户端、共享传输层 | 构建来源与工厂映射。外部 Store 每次读取独立作用域，网关单例不捕获 scoped 服务。`IEnumerable<IPaymentProvider>` 不能代表动态目录 |
| [Airwallex](../src/GlobalPay.Providers.Airwallex/AirwallexPaymentProvider.cs) | 中 | PaymentIntent、金额、实例内令牌与刷新锁、签名及通知解析 | 添加工厂及银行列表等受控扩展。区分固定收款主体、代收账户与订阅账户。换凭据替换实例，拒绝跨账户操作 |
| [MoMo](../src/GlobalPay.Providers.Momo/MomoPaymentProvider.cs) | 中 | VND、HMAC、IPN、产品代码和标识映射 | 绑定 PartnerCode 与回调地址，退款恢复原产品及已确认 transId |
| [ZaloPay](../src/GlobalPay.Providers.ZaloPay/ZaloPayPaymentProvider.cs) | 中至高 | AppId、Key1 / Key2、越南日期规则、跨日退款查询 | 通过网关完成建单与退款编号预生成、预校验、提交与查询。不得在切换后重新生成原请求号 |
| [宿主样例](../samples/Host/ZaloPayHost.cs) | 高 | 事务预留、事件去重、履约记录和补偿查询 | 移除构造函数中的长期 `_provider` 引用。当前 `UseSandbox / key` 分区需加租户及注册身份。远程配置读取和渠道请求放在业务事务之外 |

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

本次用 `b209635` 的两份隔离 Core 副本做了最小改动实验。原仓库的 `src`、`tests` 均未修改。实验只验证接口删除的影响，没有模拟整套 2.0。

1. 用原版 Core 分别编译 `net462` 和 `net8.0` 调用程序。通过 `IPaymentGateway` 调用 `GetProvider<T>` 和 `ResolveProviderKey`。使用空网关时，两次调用均进入原有分派并得到预期的业务异常。
2. 仅在另一份副本的 `IPaymentGateway` 接口删去这两个声明，保留 `PaymentGateway` 类中的两个公开方法。编译修改后的 Core，分别比较 API、运行未经重新编译的旧程序、重新编译调用源码。

| 检查 | net462 | net8.0 |
| --- | --- | --- |
| ApiCompat 对比修改前后 Core | 2 项 `CP0002` | 2 项 `CP0002` |
| 仅替换 DLL，执行旧程序 | 两处 `MissingMethodException` | 两处 `MissingMethodException` |
| 旧调用源码引用修改后的 Core 重新编译 | 两处 `CS1061` | 两处 `CS1061` |

**结论。** 调用方引用的是接口成员，仅保留具体类方法无法修复旧程序。扩展方法适配可减少重新编译时的改动，不能补回已编译程序集依赖的接口成员。若某条发布线承诺兼容既有 DLL，须保留其原始类型、签名和分派语义，并继续执行旧程序换 DLL 测试。

### 4.3 仓库中的具体迁移点

- 两份 README 的路由、Airwallex 通知与银行列表、ZaloPay 退款和查询示例均需更新。[示例编译脚本](../eng/Verify-Readme.ps1) 仍应运行，开发中的草案与现版可运行示例分开。
- 在 `tests/GlobalPay.UnitTests` 内检索同步访问、路由创建、自动识别、方式聚合及报告调用，命中 **8 个测试文件、39 行**。这是指定调用点的文本统计，未包含普通支付、查单和退款改参带来的额外改动。
- [冒烟程序](../tests/GlobalPay.AotSmokeTest/Program.cs) 依赖同步枚举、路由、强类型访问及自动识别。[包消费程序](../tests/GlobalPay.PackageConsumer/Program.cs) 也使用了同步接口。正式升级时保留现版消费程序作为基准，独立增加迁移后的消费程序。
- 本次用 [Verify-Packages.ps1](../eng/Verify-Packages.ps1) 比较 `b209635` 的 SDK 源码和 `6fd5c4f`，五个包通过 API 检查，旧版和现版程序在两个可执行目标上通过，旧程序换用现版 DLL 也通过。当前 win-x64 全裁剪与 Native AOT 均发布并实际执行通过。基线通过只证明现有代码的行为。

## 5. 迁移、运行和回滚

### 5.1 如何过渡

1. **维护现版兼容性。** 在现版维护线上保留旧网关、接口和已编译程序。先为所有活跃注册建立稳定 ID，对照 [MIGRATION.md](../MIGRATION.md) 清理订单、退款和渠道标识。新旧宿主可独立部署，业务层不长期并列注入两套网关。
2. **为新版本预留数据。** 先添加可空的绑定字段与映射记录，按租户、环境、原键、收款主体及生效时间核对历史归属。只有唯一且可审计的映射才自动补齐。键被复用、环境缺失或收款主体不明的旧单留在原处理路径或进入人工核对。
3. **提供有限的源码适配。** 对固定单租户、单环境且旧键稳定的调用，在完成授权与唯一性检查后可用扩展方法映射到新绑定。无法确定唯一商户时拒绝。禁止用同步阻塞包装数据库访问，也不提供返回真实 Provider 的兼容捷径。
4. **验证再切流。** 先只读比对候选、注册 ID、收款主体、环境和产品。核对一致后按租户和注册逐批切新单。原单按持久化绑定交给唯一的处理方。禁止同时向两个版本发起同一笔支付或退款。
5. **逐步退役旧处理路径。** 查单、退款和通知都能按原绑定恢复，未结算订单、待确认退款和回调积压已迁移或处理完，再停用旧进程。回收旧字段需另做数据迁移评审。

### 5.2 交易一致性与运行代价

| 风险 | 处理和观测 |
| --- | --- |
| 冷启动、版本查询、密钥服务变慢 | 固定来源仅做内存访问。外部来源默认新单选择和提交各核验一次，首次执行另加载目标版本。记录读取延迟、命中率、构造次数、超时和故障，按实际业务峰值压测 |
| 网络超时、取消、重复提交 | 首次外发前持久化稳定请求号和金额币种。未知结果保留预留并按原绑定对账，禁止生成另一笔请求或切换收款主体。Airwallex 只有请求号时不能当作 PaymentIntent ID |
| 并发退款、重复回调 | 原子预留可退额。只有明确未发送或已确认失败才按规则释放。验签并核对原单后，以租户、环境、注册 ID、事件 ID 去重。迁移前后共享去重约束和履约记录 |
| 配置错误或撤销延迟 | 观察各节点最低配置版本、失效传播延迟和待对账积压。固定来源需协调重建实例。紧急撤销必须覆盖仍在线的旧处理方，禁止回退到旧凭据 |
| 版本混装 | 协调升级 Core、DI 和实际使用的渠道包，检查 NuGet 依赖下限。保留现版和新版独立的部署单元，避免把不同主版本的同名接口混入同一依赖图 |

**回滚顺序。** 出现错绑、跨账户调用、撤销后仍发起新交易、重复履约或无法恢复原单时，立即停止受影响注册的新交易。暂停并核对在途请求。只向已验证归属和凭据有效的旧入口恢复新单。已由新版接收的订单保留其查单、退款与回调路径。配置回滚使用更高版本，保留绑定和去重数据。禁止直接回滚到无法识别新绑定的旧程序。

## 6. 放行条件

| 阶段 | 必须验证 | 阻止继续放量的情况 |
| --- | --- | --- |
| P0 契约验证 | 现版源码、已编译消费者、自定义网关和路由逐项评估。新主版本对 `b209635` 生成 API 差异，逐项审批预期变化。保留现版的完整兼容性检查 | 有未解释的接口消失、无法迁移的调用或仅靠全局忽略错误通过检查 |
| P1 固定来源 | DI 和独立构建器复用同一解析逻辑。静态模式外部 Store 调用为 0。金额、签名、路由冲突、异常与回调归属保持可追溯 | 需要数据库才能启动固定商户，或固定模式依赖缓存枚举 |
| P2 Airwallex 试点 | 两租户、两环境、同名键、固定和数据库混合、同主体迁库、轮换与停用。错误绑定时渠道请求为 0。100 个同版本并发冷请求在单进程只构造一次，取消一名等待者不影响其余调用 | 串用账户或令牌、旧版本回填、重复构造、共享任务持有请求作用域 |
| P3 交易与渠道 | 两节点模拟 v7 迟到、v8 失效、丢通知和配置库故障。验证 MoMo IPN、ZaloPay 跨日退款、Airwallex 退款通知、重复回调与未知结果 | 超过声明停用时限、验签绕过、重复预留或重复履约 |
| P4 对外发布 | 路由候选分页一致性、聚合部分失败、渠道扩展、示例迁移、商户沙箱与回滚演练。三目标构建、单测、双语示例、消费程序、全裁剪和 Native AOT 实际执行新路径 | 只有静态冒烟通过、旧单无法恢复、关键扩展无替代或没有可行回滚路径 |

[现有 CI](../.github/workflows/verify.yml) 的包兼容检查会把任何破坏性差异判为失败。2.0 开发线需把与现版的差异审查、迁移程序编译运行、同一主版本内的兼容性回归分别验证。保留旧线原有门槛，不能用新版基线掩盖未审查的变化。
