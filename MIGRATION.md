# GlobalPay SDK 2.x 迁移指南

| 当前接入 | 建议先做的检查 |
| --- | --- |
| 1.x | 先完成[网关迁移和历史归属核对](#从-1x-升级到-200)，再应用下节的 2.1 变更 |
| 2.0.0 | 对照[预览版检查表](#本次预览版升级检查)核对配置、支付、授权、回调和在途退款 |
| 早期 2.1 预览版 | 优先盘点[未发送预留](#从旧的-21-预览版迁移预留)、[MoMo 确认记录](#升级-momo-手动确认)和[中断的退款查询](#复核中断的退款查询) |

升级时统一实际引用的包版本。库提供 `net462`、`netstandard2.0`、`net8.0` 三套程序集。.NET 6 宿主选择 `netstandard2.0`，.NET 10 宿主选择 `net8.0`。可用[包消费脚本](eng/Verify-PackageRuntimes.ps1)验证宿主加载的程序集和运行结果。

## 从 2.0 升级到 2.1 预览版

[IPaymentGateway](src/GlobalPay.Core/Abstractions/IPaymentGateway.cs)相对 2.0 未增加必实现成员。原有按条件路由、按绑定提交和渠道编号助手保留。[按键准备和按选择提交](src/GlobalPay.Core/Merchants/PaymentPreparation.cs)是扩展方法，需要重新编译才能调用。Controller、授权、持久化、对账与履约由宿主负责。

1. **补齐元数据。** 在 `GetRevisionAsync` 和目录分页中用渠道的 `Describe(options)` 构造描述符。同一修订的产品设置、默认回跳与通知地址须和 `LoadAsync` 返回的快照一致。按需读取生成摘要所需的配置，无需读取凭据。只做管理或验签的 Airwallex 注册可在无密钥投影上使用 `with { SupportsPayments = false, Methods = Array.Empty<AvailablePaymentMethod>() }`。手写旧描述符缺少 `Preparation` 时，新按键重载在预留前返回 `MERCHANT_CONFIG_INVALID`。旧条件重载仍能返回未准备的请求，不提供预留指纹保证。
2. **准备原单。** 按[中文示例](README.zh-CN.md)用 `ResolveBindingAsync(scope, key, request, ct)` 取得绑定、修订和有效请求。保存稳定编号、精确金额、产品、路由条件与 `SelectionFingerprint`。事务提交后调用 `CreatePaymentAsync(choice, ct)`。不要再替换选定请求中的编号。ZaloPay 已生成或检查 `app_trans_id`，退款用 `PrepareRefundAsync` 一次生成并校验 `m_refund_id`。跨日只按原号核对。
3. **统一标识。** 保存 `PaymentIdentifiers` 和 `RefundIdentifiers`。[按字段恢复示例](README.zh-CN.md#按字段恢复原单)保留币种精度与完整账户归属。Airwallex 旧交易引用对应意图 ID，越南渠道退款引用对应已确认成交号。相同含义的旧字段与新字段冲突会在发送前报错。保留旧字段的读取支持，禁止把客户端动作令牌当作成交号。原始返回值和结构化对象均不应直接写日志。
4. **复核变化。** 只轮换凭据、主体与交易条件不变时可以提交。默认产品变更时继续使用仍有效的原产品。原产品失效或配置端点变化会触发 `PAYMENT_ROUTE_CHANGED`，商户停用或归属变化分别检查 `MERCHANT_DISABLED` 和 `MERCHANT_BINDING_MISMATCH`。最后一次校验后仍可能发生变更。通信超时、取消等未知结果应保留预留并核对原单。
5. **调整渠道处理。** Airwallex 拒绝订单级 `NotifyUrl`。未列在静态描述中的动态产品需要显式指定商户，创建前查询实时可用性。管理或验签服务可单独配置相应凭据，不需要支付密钥。MoMo 创建、查询和退款的请求错误如 `10`、`42` 保留在 `GlobalPayException.ProviderErrorCode`。`40`、`41`、`43` 和未知交易状态按 `Pending` 处理。验签后的非终态通知也不能覆盖已确认终态。
6. **核对读取成本。** 点查和分页共用 `MaxConcurrentMetadataReads`，完整读取用 `MaxConcurrentLoads`，默认分别为 16。`LoadTimeout` 覆盖排队。监控 `OnStoreReadCompleted` 了解等待、耗时与异常。建议保留 `MetadataLifetime = 0`，实测后再决定是否接受短暂旧配置。

### 本次预览版升级检查

**先检查商户配置，再切换交易服务。** 结合[可编译的示例](README.zh-CN.md#实扣金额与授权确认)核对宿主的入账、退款和履约逻辑。

| 位置 | 升级前的操作 |
| --- | --- |
| Airwallex 验签 | 固定和外部配置均需订阅密钥、预期账户（优先 `WebhookAccountId`，否则 `OnBehalfOfAccountId`）和正的 `WebhookTimestampTolerance`。仅提供密钥也会启用验签。只做支付且不接收回调的服务可显式设 `EnableWebhooks = false` |
| API 传输 | SDK 默认客户端和 DI 命名客户端都关闭自动重定向和 Cookie。自备客户端或传输要自行应用相同策略。固定支付注册的 `CustomBaseUrl` 须为可信的 HTTPS 绝对地址，不能包含用户信息、查询或片段。宿主控制允许的域名。外部配置仍禁止覆盖主机 |
| 超时与正文大小 | 默认传输的 `PaymentHttpOptions.Timeout` 为 30 秒，覆盖响应正文，较短的客户端超时优先。`MaxResponseBytes` 要求正数，默认 1 MiB，与 `HttpClient.MaxResponseContentBufferSize` 取较小值。成功和错误响应均按解压后读到的字节计数。`RESPONSE_TOO_LARGE` 保留 HTTP 状态码，正文为空。出站后结果不明时先核对原单 |
| 自动路由 | `Any` 在商户排序前检查 MoMo 默认产品的金额限制。显式指定产品或商户时不回退。Airwallex 白名单仅有一个匹配产品时自动固定，有多个时请指定代码，前端按 `NextAction.PaymentMethodCode` 限制收银台 |
| 支付状态 | Airwallex 的 `Amount` 仍为意图金额。`CapturedAmount` 表示实扣，缺失时为 `null`。创建、查单和支付通知均保留渠道原码。`SUCCEEDED` 但实扣缺失或不等于订单金额时返回 `Pending`。核对历史部分扣款，暂停自动履约，禁止据此重扣。退款额度按已核实的实扣与历史退款计算 |
| MoMo 两步支付 | `AutoCapture = false` 仅适用于 `captureWallet` 和 `payWithCC`。查单时传入含原绑定的 `Payment`、渠道订单号和 `ExpectedAmount`。需同时得到 `Authorized`（`9000`）及 `PaymentResult.Authorization`。保存决策和独立请求号，传原查单结果给 `ConfirmMomoPaymentAsync`。建单结果和手工拼装的结果无法确认。重启或超时先重新查原单，禁止换号重试或改为相反操作 |
| 退款查询 | 用 `QueryRefundAsync` 传原绑定、原付款标识、商户退款号、原退款请求号、已知的渠道退款号和预留退款金额。Airwallex 必须有渠道退款号，缺失时用已验签的通知或后台对账。MoMo 未找到对应退款明细时保持待核对。ZaloPay 沿用原 `m_refund_id`。结果未知时保留额度 |

**统一准备退款。** 同步升级 Core、渠道包和使用中的 DI 包。新代码在预留前调用 `gateway.PrepareRefundAsync(binding, request, ct)`。以返回的请求为准，原子保存编号并占用可退金额后再提交。三渠道共用[可编译示例](README.zh-CN.md#退款与跨日查询)。现有 `RefundAsync`、`QueryRefundAsync` 和 `PrepareZaloPayRefundAsync` 不需要改签名。已发出的旧退款保留原编号，超时后只对账。

- 自定义网关和装饰器可实现 `IRefundPreparationGateway`，执行授权后原样转发。自定义可退款渠道可实现 `IRefundPreparationProvider.PrepareRefundRequestId`，只做本地校验和取号。缺少能力时新入口返回 `UNSUPPORTED_OPERATION`，旧提交路径继续可用。
- 原有 `MomoRefundConflictException` 和 `ZaloPayRefundConflictException` 类型保留。通用捕获使用 `error.InnerException is IRefundConflictEvidence evidence`。Airwallex 核对归属后也可提供冲突证据。身份错误、格式异常和传输失败可能没有证据。参见[重启恢复与冲突处理](docs/refund-recovery.md)。

**退款响应校验**　发生协议冲突时保留原请求号和退款占用，禁止自动换号补退。`PaymentProtocolException` 的内部异常记录的观测值仅供复核。

- Airwallex 创建和查询退款时核对元数据、请求号、支付意图、关联账户和金额。支付意图与退款对象显式返回的 `connected_account_id` 必须匹配原代收账户。事件账户和代收账户不同且归属不明时，按[账户核对规则](docs/webhook-architecture.md#airwallex-支付与退款账户核对)转查单或查退。升级前用实际订阅版本的支付和退款样本验证账户字段。
- MoMo 提交退款和查退的匹配明细中，金额缺失或为 `null` 仅允许出现在非成功结果中。显式非正金额或与预留不符时，即使状态为失败，也会抛出 `PaymentProtocolException`。内部的 `MomoRefundConflictException` 保留观测金额、有效退款流水及状态码。不要仅凭观测状态释放额度。
- ZaloPay 查退响应没有金额或金额为 `null` 时仍可读取状态，金额为零、负数或与预留不符时抛出 `PaymentProtocolException`。发生编号或金额冲突时，`InnerException` 为 `ZaloPayRefundConflictException`。

**MoMo 退款编号迁移**

1. 提交退款时，`ProviderRefundRequestId ?? IdempotencyKey ?? MerchantRefundId` 决定最终请求号。前两项同时提供时必须一致。[官方退款接口](https://developers.momo.vn/v3/docs/payment/api/payment-api/refund/)将 `requestId` 限制为 50 个字符。[请求校验](src/GlobalPay.Core/Models/PaymentContracts.cs)检查冲突和空白，未限制长度。宿主在预留前校验最终值，已发出请求的编号必须原样保留。
2. 保存 [RefundIdentifiers](src/GlobalPay.Core/Models/TransactionIdentifiers.cs)。失败结果的旧顶层 `RefundResult.ProviderRefundId` 可能为 `"0"`，结构化字段此时为 `null`。不要把占位值写入查退请求。若已有正数退款流水，后续响应缺失该字段时保留已知值。
3. [查退](src/GlobalPay.Providers.Momo/MomoRefundQuery.cs)以原商户退款号定位订单，再校验对应明细。查询报文的请求号由 SDK 另行生成。只看到查询成功但缺少匹配项时继续保留额度。

**ZaloPay 付款查询与退款查询分开判断。** [付款查询](src/GlobalPay.Providers.ZaloPay/ZaloPayPaymentProvider.cs)中 `return_code=1` 却仍标记 `is_processing` 会触发协议异常。对于 `return_code=2`，子码 `-54` 映射为过期，`-332`、`-333` 映射为失败，其余保留待核对。查退使用独立的状态映射，跨日保留预留时的完整 `m_refund_id`。

**使用 SQLite 示例的宿主**可先在现有库执行只读检查。生产系统如将同一收款主体映射到多个注册，应按真实收款主体和环境定义唯一范围。

```sql
SELECT scope, settlement, COUNT(*) AS claims
FROM attempts
WHERE settlement IS NOT NULL
GROUP BY scope, settlement
HAVING COUNT(*) > 1;
```

存在历史重复归属时，示例会停止初始化，保留记录供核对。先确认实际收款与履约归属，再迁移。唯一索引生效后，同一分区的第二次认领将记入 `settlement_conflicts`，不会产生新的履约任务。另一个方向的重复支付，即同一业务订单收到两笔独立付款，仍记入 `duplicate_payments`。

### 外部商户配置与测试依赖

使用 SQLite 配置示例的节点应先运行 `Initialize` 创建通知游标表。节点 ID 在重启时保持稳定，同时运行的网关各用独立 ID。状态读取始终走主库，按[部署与失效验收](docs/dynamic-multi-merchant.md#部署与失效验收)核验通知、缓存过期与副本滞后。SDK 不提供跨进程消息总线。

- 列表、自动路由和聚合需要 `IPaymentRegistrationDirectory`。切换到 `Draining` 前保存旧单和回调的绑定。该状态允许原单操作和 MoMo 授权决策，不能通过 `GetRegistrationAsync` 重新获取绑定。见[状态表](docs/dynamic-multi-merchant.md#商户状态与失败处理)。
- 正数 `MetadataLifetime` 允许旧配置短时生效。显式失效历史独立保留最多 `MaxEntries` 个地址的版本下限，重启后依赖权威源。用[并发实测与复现脚本](docs/benchmarks/README.md)比较容量、命中、频繁淘汰和模拟回源次数。不要直接套用热缓存测试中的 5 分钟有效期。

测试工程使用 `Microsoft.Data.Sqlite` 10.0.16 和 `SQLitePCLRaw.bundle_e_sqlite3` 3.0.5，并直接检查运行中的 SQLite 版本。复制宿主示例时请独立检查自己的依赖和实际加载版本，参考 [GHSA-2m69-gcr7-jv3q](https://github.com/advisories/GHSA-2m69-gcr7-jv3q)。五个 SDK 包均不引入 SQLite。

### 接入渠道能力发现

1. 同步升级 Core、所用渠道及 DI 包。原 `IPaymentGateway`、`IPaymentProvider` 和现有执行方法保持兼容。要按账户展示操作，在服务端鉴权后调用 [gateway.GetCapabilitiesAsync(saved, ct)](README.zh-CN.md#查询商户可用的渠道能力)。旧代码可继续直接执行交易，无须先探测。
2. 独立构建器和 DI 创建的内置网关已实现 `IPaymentCapabilityGateway`。自定义网关或装饰器需显式实现并转发该接口，按自身权限进一步收窄结果。不支持发现的网关返回 `UNSUPPORTED_OPERATION`。旧描述若未声明能力，返回 `None`，已有执行路径不变。
3. 对外部配置库，按同一已提交版本生成点查与目录元数据。已有完整设置时继续用渠道的 `Describe(options)`。只读无密钥字段时，使用下表的投影方式。无需为查询读取密钥、实例化决策存储或请求渠道。
4. 改变角色、回调、决策存储或商户状态时递增版本并通知每个进程失效。重启后从数据库重建描述，保留原绑定。不要持久化网关的能力快照或只保存枚举数字来还原扩展操作。固定注册变更需重建网关。参见[能力矩阵与重启行为](docs/dynamic-multi-merchant.md#按原绑定发现渠道能力)。

| 外部渠道描述 | 同一版本中应保存的非敏感配置 |
| --- | --- |
| [Airwallex](src/GlobalPay.Providers.Airwallex/AirwallexPaymentProvider.cs) | `Describe(options, supportsPayments, canVerifyWebhooks, canManageWebhooks)` 分别传支付、有效验签及独立管理角色。只传空白密钥无法区分三种角色。仅验签或仅管理时务必关闭支付，避免参与下单路由 |
| [MoMo](src/GlobalPay.Providers.Momo/MomoPaymentProvider.cs) | `Describe(options, hasConfirmationStore)` 传各执行节点是否配置同一持久化决策存储。投影中保留环境和可信 `DefaultIpnUrl`。沙箱实例内互斥不能跨节点或重启 |
| [ZaloPay](src/GlobalPay.Providers.ZaloPay/ZaloPayPaymentProvider.cs) | `Describe(options)` 保留环境、可信 `DefaultCallbackUrl` 及产品设置。缺少外部回调时不展示建单，原绑定仍能查退 |

### 接入三渠道统一补查

- 同步升级 Core 和渠道包，重新编译调用方。保留现有 `QueryPaymentAsync` 调用。需要恢复中断的支付时，导入 `GlobalPay`，用 [FindPaymentAsync](src/GlobalPay.Core/Gateway/PaymentLookup.cs) 一次查询原绑定。见[可编译示例与返回规则](README.zh-CN.md#建单中断后统一补查)。
- **早期 2.1 预览版有一处破坏性变更。** `FindAirwallexPaymentByMerchantOrderIdAsync` 已移除。将实例扩展调用或显式静态调用改为 `gateway.FindPaymentAsync(binding, query, ct)`，原参数和可空返回类型保持一致。重新编译所有引用旧方法的程序集，包含类库和后台任务。只替换 DLL 可能触发 `MissingMethodException`。使用标准网关的 2.0 调用方没有这个入口。见[前后对比图](docs/public-api-review.md)。
- 原 `IPaymentGateway`、`IPaymentProvider` 无新增必实现成员。SDK 的独立构建器和 DI 都提供补查。自定义网关或装饰器要实现 `IPaymentLookupGateway` 并在授权后转发。自定义渠道实现 `IPaymentLookupProvider`。缺少能力报 `UNSUPPORTED_OPERATION`，不能将其当作查无此单。
- 恢复 `PaymentIdentifiers`、原业务单号和预留金额币种。MoMo、ZaloPay 必须保留建单前预留的 `ProviderOrderId`。仅传 `MerchantOrderId` 的旧式调用代表该值就是实际发往渠道的 `orderId` 或 `app_trans_id`。不确定时先核对，不能为丢失的尝试编号猜测替代值。
- MoMo 的 `42` 仍抛出渠道错误。ZaloPay 的 `2/-101` 在无冲突证据时仅由补查返回 `null`，原查单继续返回 `Pending`。补查遇到 `-92`、`-401`、`-402` 抛出保留子码的请求错误。原受理记录、已知渠道编号和已确认的终态不会因一次空结果而失效。
- 验收时在建单后丢弃响应，重启两个进程同时补查，确认没有第二次建单。跨日恢复 ZaloPay 原日期，检查 MoMo 授权条件及 Airwallex 重复回调。参见[独立进程回归](tests/GlobalPay.UnitTests/MerchantProcessTests.cs)和[并发隔离测试](tests/GlobalPay.UnitTests/PaymentLookupConcurrencyTests.cs)。

### 升级 Airwallex 登录与补查

1. **先升级存储。** 商户注册、订单、尝试、端点及其他保存原绑定的记录都要能读写可空的 `LoginAsAccountId`。保留 `AccountId` 作为代收账户。原构造函数仍可用，新重载最后两个参数为 `accountId`、`loginAsAccountId`。旧绑定默认登录账户为空。不要从当前默认账户推断旧单身份。
2. **再升级进程。** [SQLite 示例](samples/Host/SqliteAirwallexStore.cs)的 `Initialize()` 在事务中增补 `login_account`，旧记录保留 NULL。上线前升级主库和配置副本，更新支付、对账、回调、管理和任务节点。旧节点无法表达新身份，启用前先排空。回退时保留能识别完整绑定的服务处理已发生交易。
3. **按密钥授权启用。** 需要支付登录账户时设置 `AirwallexOptions.LoginAsAccountId`。同一 Client ID 下改登录账户也要新建注册。旧单留在原绑定。支付登录、订阅管理登录、代收和验签分别配置。支付与订阅管理默认沙箱均为 `https://api.sandbox.airwallex.com`，核对代理与出站白名单。直接引用 `SandboxBaseUrl` 常量的调用方须重新编译。生产地址不变，外部注册和订阅管理仍拒绝自定义地址。
4. **接入补查。** 传原绑定、商户单号、预留金额和原请求号给 `FindPaymentAsync`。若已知意图 ID，一并传入，SDK 会直接按 ID 读取。旧单缺少尝试证据、存在多条结果或回传请求号冲突时先核实归属。查不到时保留原预留，禁止自动重新建单。
5. **核对业务字段。** `PaymentResult.Metadata` 和 `WebhookEvent.Metadata` 保留渠道实际返回的支付信息，默认 System.Text.Json 序列化忽略这两个属性。如果回调消费依赖这些字段，显式保存必要值并同步更新消费者。详见[补查与重启恢复](docs/airwallex-recovery.md)。

### 复核中断的退款查询

[SQLite 宿主示例](samples/Host/ZaloPayHost.cs)初始化时会创建 `refund_checks` 和 `refund_reviews` 表。前者记录尚未完成的查退，后者保留首次冲突。使用自有数据库时，可以在业务表中增加复核标记或独立状态。SDK 的 `RefundStatus` 仅包含 `Pending`、`Succeeded` 和 `Failed`，不要把宿主的 `Review` 直接反序列化为该枚举。

同步升级访问同一数据库的所有退款进程，确认退款入口、后台任务和回调处理都检查复核标记。切换前按[处理对照表](docs/refund-recovery.md#如何区分重复请求超时和退款冲突)验证超时不会改写终态，冲突后重启仍会拦截补退。旧版本若曾在退款失败后收到协议异常，请先按原 `m_refund_id` 核对渠道记录，升级无法还原过去未保存的冲突。

- 发出查询前登记，完成时只清理自己的 `check_id`。查退超时保留原状态。对于已记录为失败的退款，仍有在途查询时先暂停复用对应额度。若出现可归属的金额或流水冲突，或新终态与原终态相反，保留原流水并转入人工复核。
- 进程异常退出可能留下 `refund_checks` 记录。先暂停该支付尝试的补退，按 `scope`、`refund` 和 `check_id` 确认原查询已停止，核对原退款与所有已发出的补退。确认渠道结果和本地状态一致后，仅清理已复核的中断记录。不能只按 `started_at` 过期时间删除。存在矛盾时保持冻结，清理查询记录不会解除 `Review`。

### 升级 MoMo 手动确认

先恢复原 `PaymentIdentifiers`，传入原绑定、渠道订单号和 `ExpectedAmount` 查单。授权阶段尚无成交流水，`Payment.ProviderTransactionId` 和 `Payment.AccountId` 必须为 `null`。核对渠道、合作伙伴号、注册键、环境、授权号及金额后，SDK 才会签发进程内的 `PaymentResult.Authorization`。仅有 `9000`、数字请求号或 IPN 都不足以执行指令。重启后重新查单，不能从数据库反序列化该凭据。

1. 暂停旧实例的手动确认，盘点已经发出和仍待核对的命令，保留原决策和请求号。升级前把这些记录导入共享存储。缺少证据的历史授权保持冻结，先按原单核对。空库无法识别旧版本已经发送的指令。
2. 将 [IMomoConfirmationStore](src/GlobalPay.Providers.Momo/IMomoConfirmationStore.cs) 的实现赋给所有固定和动态注册的 `MomoOptions.ConfirmationStore`。生产环境缺少存储时，手动确认会在出站前返回 `MOMO_CONFIRMATION_STORE_REQUIRED`。自动扣款和查单无需该存储。沙箱默认保护仅在单个 Provider 生命周期内有效，达到 4,096 笔时停止新增。
3. 存储按环境和实际合作伙伴号分别保证渠道订单号、授权号和确认请求号唯一。持久化完整原绑定、原支付标识、金额、动作和请求号，对重复和冲突返回 `false`。只有首次成功提交事务才能返回 `true`。配置轮换和同一商户的不同注册名必须访问同一份记录。禁止在 HTTP 期间持有数据库事务。
4. [SQLite 示例](samples/Host/SqliteMomoConfirmationStore.cs)适用于同机共享数据库。部署时运行 `new SqliteMomoConfirmationStore(path).Initialize()`，运行期各进程指向同一文件。多机使用带唯一约束的权威数据库。只允许经服务端授权的任务调用 `Find(binding, providerOrderId)` 和 `ReconcileAsync(gateway, binding, providerOrderId, ct)`。重启后重新查单，凭据不落库。
5. 收到 `MOMO_CONFIRMATION_RESERVED`、超时、进程中断或完成写入失败时，沿用原记录查询。查到状态与原决策匹配且金额和流水一致才写终态。相反终态、缺少证据和授权长期未变化需要人工核对。提交后、出站前崩溃也会保留 `Pending`，没有自动解锁或补发。不得清库或换号重试。

[确认实现](src/GlobalPay.Providers.Momo/MomoConfirmation.cs)先认领当前授权对象，再调用 `TryReserveAsync`，持久化成功后才允许发送。只有确认成功的扣款或取消才调用 `CompleteAsync`。新的查单对象仍受原决策约束。用[并发决策测试](tests/GlobalPay.UnitTests/MomoDecisionTests.cs)和[进程重启测试](tests/GlobalPay.UnitTests/MomoDecisionProcessTests.cs)核对宿主实现。

### 从旧的 2.1 预览版迁移预留

[指纹实现](src/GlobalPay.Core/Merchants/PaymentPreparation.cs)按交易实际包含的字段选用格式，优先级为 v5、v4、v3、v2、v1。只有不涉及高版本条件时才使用下一种格式。没有订单明细和关联字段时，存在渠道条件用 v2，否则用 v1。各版本均为 44 个 Base64 字符。应用应原样保存，不按长度判断版本，不根据今天的默认值补算。

**v5 适用范围**　仅当绑定中有支付登录账户时使用，包含该账户和 v4 的全部约束。登录账户为空的历史预留仍按 v1 至 v4 计算。核对身份时不可移除该字段来通过旧指纹校验。

**v4 适用范围**　未启用 v5 时，三个渠道有非空白 `Description` 或非空 `Metadata` 时都使用 v4。按原值保存，元数据键按序号排序后逐项编码，空字典和未提供相同。Airwallex 显式提供 `StatementDescriptor`（包括空字符串）、ZaloPay 提供非默认 `ItemsJson`、自定义 `EmbedDataJson` 字段或 `ExplicitAppTimeMs` 时也使用 v4。含自定义字段的 JSON 要保存完整原文。只含回跳或支付偏好的嵌入数据仍可用已固定的路由和地址恢复。无上述新增字段时遵循下表。

| 未触发 v5 或 v4 时的原预留 | 恢复与提交规则 |
| --- | --- |
| Airwallex | 原 `CustomerId` 为 `null` 时保留原格式。提供了客户字段时使用 v3。必须从原记录核对客户信息，不能用字段缺失推断原值为空。旧预留未固定产品且当前商户有白名单时返回 `PAYMENT_ROUTE_CHANGED`，确认从未发送后再按下文重新准备 |
| 没有额外条件的旧渠道 | 仅轮换凭据且有效条件不变时仍可提交 |
| MoMo | 保存生效的 `AutoCapture` 布尔值和原 `ExtraData`。非空 `ExtraData` 使用 v3，否则沿用 v2。未传入时新预留默认自动扣款。手动授权后用 `ConfirmMomoPaymentAsync` 确认或取消。`Authorized` 不能直接按已结算履约 |
| ZaloPay | 使用 v3 绑定实际 `app_user`。保存准备后的 `ReturnUrl`、原始 `app_trans_id`、生效的 `BankCode` 和业务扩展字段。显式 ATM、CC 与空银行码加支付偏好属于不同条件 |

v1 是 32 字节摘要。v2 至 v5 是版本字节加完整 SHA-256 摘要。旧版本无法证明后来新增的条件。先冻结和核对旧预留，即使长度一致或恢复时可选字段为空也需要核对。提交时发现摘要不同或仅丢失路由、指纹其中之一，会返回 `PAYMENT_ROUTE_CHANGED`。旧目录无准备规则且仍按绑定提交时，允许保留原先无指纹的路由。两者都丢失的输入与历史直接提交无法区分，宿主须先验证记录完整性。已确认成交的查单、验签和退款走原绑定，不需要重建下单指纹。

1. 先按租户、环境和原绑定盘点历史尝试，冻结旧预留的自动提交。原始值齐全且能证明请求从未出站时，按原主体、编号和实际条件重新准备，逐项核对后通过事务更新未发送记录。保留原值以供追溯。
2. 原值不明、超时或可能已经发出时，禁止删指纹改走直接提交。按原订单和请求号核对，待结果明确后再决定下一步。遇到跨日 ZaloPay 编号不可复用来建单时，仍用原号查单。
3. 在所有实例切换到相同版本之前，保证同一尝试只由理解其预留格式的版本处理。回退时只暂停受影响商户的新单，保持查询、回调去重与退款占用。

### 越南渠道的旧字段核验

查单提供 `Payment.PaymentAttemptId` 时必须同时保留原渠道订单号，可放在 `Payment.ProviderOrderId` 或顶层 `ProviderOrderId`。两处一致时也接受。缺号、空白或冲突在支付 HTTP 前抛出 `ArgumentException`。旧标量查单仍接受原业务号。不要以删掉尝试号的方式绕过校验。

查单时，顶层 `ProviderTransactionId` 可能来自创建时的请求号或令牌。单独提供它不代表核验返回的成交流水。传入 `Payment.ProviderOrderId` 定位原单，已知成交号放入 `Payment.ProviderTransactionId`，同时传入原单 `ExpectedAmount`。成功响应的结构化流水不匹配会抛出 `PaymentProtocolException`。新旧流水字段明确冲突会在出站前抛出 `ArgumentException`。

退款时，为保留旧客户的调用方式，`Payment == null` 仍可使用顶层数字成交号。只有已经核实来源的 `transId` 或 `zp_trans_id` 才能这样使用。数字格式本身不证明已成交。迁移时先按数据来源区分创建令牌、请求号、订单号和成交流水。无法确认时暂停自动退款，沿原绑定查询或核对可信通知。提供 `Payment` 后缺失成交号会直接拒绝，即使同时传入顶层字段也不会回退。

### 版本与回退

`./eng/Verify-Packages.ps1 -OutputDirectory artifacts/sdk` 在空目录导出已测试的五个包。CI 使用 `2.1.0-preview.<运行号>.<重跑序号>`，本地验证使用独立随机后缀，直接 `dotnet pack` 的 `preview.local` 只供开发。保留历史 `2.0.0` 包。仓库默认生成预览版本。默认 2.x 比较基线为 `5ad9591`，可用 `-V2Baseline 0741cbc` 复核更早的 2.0.0。保留基线提交的完整历史，若采用压缩合并，需先将基线保存在长期可达的引用中。

先按商户执行沙箱支付、延迟通知、跨日核对、退款和轮换演练。回退先停新单，保留已创建的编号、预留和事件去重记录。旧程序不能处理新增状态时，由原版本继续服务在途订单。

#### 上线前沙箱验收

仓库自动化使用模拟响应。实际开通的每个商户和产品还需在沙箱记录以下结果，日志仅保留脱敏编号、实际支付条件、状态和核对时间。

| 渠道 | 操作 | 验收条件 |
| --- | --- | --- |
| Airwallex | 按原登录和代收账户建单，模拟响应丢失与补查、全额和部分扣款、查单与通知乱序、退款查询、凭据轮换 | 只对足额扣款履约一次，缺少实扣转复核，退款金额与原预留一致 |
| MoMo | 分别预留自动扣款与手动扣款，重启后还原，验证授权、确认或取消、延迟 IPN 和同单多笔退款 | 授权不履约，确认流水可追溯，每次退款仅按匹配明细核对 |
| ZaloPay | 核对回跳和银行模式，模拟建单超时、跨越越南零点、延迟通知、退款受理及查询 | 按原编号核对，未知结果保留额度，重复事件只履约一次 |
| 动态商户 | 多节点轮换和停用、漏收失效、读源落后、缓存淘汰和重启 | 各节点在承诺时限内停用。无法取得可信新版本时拒绝调用 |

## 从 1.x 升级到 2.0.0

**需要修改源代码并重新编译所有网关调用方。** 把 Core、DI 和实际使用的渠道包一起升级到相同的 2.x 版本。目标框架仍为 `net462`、`netstandard2.0` 和 `net8.0`。.NET 6 通过 `netstandard2.0` 使用现有包，.NET 10 使用 `net8.0`。在 Windows x64 上可运行 `./eng/Verify-PackageRuntimes.ps1 -PackageSource artifacts/sdk` 检查程序集选择并执行模拟交易。.NET 6 兼容性测试项目单独关闭旧框架提示，库和宿主不修改该设置。可通过 [中文 README](README.zh-CN.md) 或 [English README](README.md) 获取可编译示例，完整 API 对照见[架构影响评审](docs/payment-gateway-v2-impact.md)。

| 1.x 场景 | 2.0 操作 |
| --- | --- |
| 固定多商户 | 保留 `AddAirwallex(options)` 等注册。简写默认租户为 `default`、注册 ID 为规范化注册键。自有租户或已有稳定 ID 使用 `AddAirwallex(binding, options)` |
| 按注册键取 Provider | 使用授权后的 `PaymentScope` 和 `GetRegistrationAsync` 读取无密钥元数据。执行时传 `PaymentBinding`。网关不返回 Provider |
| 自动路由并创建 | `ResolveBindingAsync` 返回绑定、版本和有效请求。事务提交预留后再 `CreatePaymentAsync`。查单、退款和通知只恢复原绑定 |
| 枚举与收银台 | `ListRegistrationsAsync(scope)` 仅列出可接新单的商户。`GetPaymentMethodsReportAsync` 在范围内报告部分失败，检查 `BindingFailures`。自动选路和聚合需要一致的目录分页 |
| 支付与退款通知 | 将受信任端点映射到一个绑定，调用 `VerifyNotificationAsync`。按 `PaymentNotification`、`RefundNotification` 和未知事件分别处理。移除自动猜测商户的代码 |
| 渠道扩展 | 银行用 `GetAirwallexBanksAsync`。新订单通过 `ResolveBindingAsync` 预留编号。三个渠道优先用 `PrepareRefundAsync`，ZaloPay 单独取号、校验和旧准备入口仍可用。退款查询统一走 `QueryRefundAsync`。原始授权 HTTP 调用需在受信任的渠道集成中另行审查 |
| 自定义实现 | 重写网关、装饰器和模拟对象。`IPaymentRouter` 接收描述符集合。固定 Provider 需声明渠道与环境，外部商户还需声明身份并注册显式工厂 |

### 先确定历史归属

1. **建立映射。** 以租户、环境和规范化注册键唯一确定地址。在租户和环境内分配不可复用的注册 ID，记录渠道、收款主体和代收账户。Airwallex 使用 `ClientId`、`OnBehalfOfAccountId` 和可选的 `LoginAsAccountId`，MoMo 使用 `PartnerCode`，ZaloPay 使用 `AppId` 的十进制字符串。
2. **扩展存储。** 在支付尝试、退款、事件去重和履约记录中保存原绑定或关联到不可变的绑定表。保留尝试号、业务订单号、金额币种与精度、有效产品、渠道编号和预留状态。配置版本用于审计，后续操作根据原绑定核验当前有效版本。
3. **逐笔回填。** 按旧环境、键、收款主体和生效时间核实归属。不唯一的记录继续交由旧处理方或人工核对。不要直接用今天的配置补齐历史记录。[ZaloPay 示例](samples/Host/ZaloPayHost.cs)仅在宿主明确传入 `importVerifiedLegacyScope: true` 时，才在同一事务迁移已核实的旧分区、退款、回调和履约记录。
4. **迁移写入。** 新支付在出站前唯一预留，退款同时预留额度。Airwallex 必须提供稳定请求号，可通过 `ProviderRequestId`、`IdempotencyKey` 或 `PaymentAttemptId` 传入。ZaloPay 要先生成并保留 `ProviderOrderId`、`ProviderRefundRequestId`。如果预留已存在，按原编号对账。禁止为未知结果重新生成编号或更换收款主体。

### 数据库接入和切流

- 单一外部 Store 提供按地址读取元数据、按绑定和版本读取密钥快照的能力。按渠道调用无参注册方法。参见 [SQLite 商户存储](samples/Host/SqliteAirwallexStore.cs)。同一主体从固定注册迁到数据库时保持绑定不变，撤出固定地址前冻结写入并排空在途操作，禁止两个来源同时接管地址。
- 默认逐次读取权威元数据。每次配置、状态或密钥变化都递增版本，提交后把地址和最低版本发到每个节点。`Draining` 拒绝新支付，允许处理原单。`Revoked` 拒绝使用相关凭据，连回调也应隔离复核。切换密钥前为延迟通知准备查单或人工复核流程。
- 外部配置禁用自定义渠道主机。MoMo 及 ZaloPay 的建单通知地址必须预先绑定为 HTTPS。Airwallex 固定和外部回调均须设置订阅密钥、校验账户和正的时间容差。订阅身份不能用于授权代收。验签后才可按原绑定查单和去重。
- 首先只读比较新旧系统选出的注册、环境、账户及产品。通过沙箱后按注册切换新单。任一时刻，同一笔支付、退款或通知只交给一个写入方。回滚时停新单、核对在途请求并保留新版的原单服务。只有确认身份、凭据和去重数据均可恢复，才将新单交给旧系统。配置回滚也要使用更高版本。
- [包检查](eng/Verify-Packages.ps1)验证两个主版本各自的二进制兼容性和[跨版本诊断](eng/ApiChanges-2.0.txt)。同主版本换 DLL 的结果不能外推到 1.x → 2.0。

---

## 历史迁移参考 · 早期版本到 1.x

下文保留从 `6fd5c4f` 升级到 `b209635` 时的字段语义和旧版处理方式，方便核对存量订单。文中的同步入口、自动识别和直接调用 Provider 属于 1.x。继续升级到 2.0 时请应用上面的网关迁移步骤。

### 交易和退款

业务订单可以有多次支付尝试。每次尝试首次出站前先保存环境、商户注册键、业务订单号、尝试号、金额、币种与精度、代收账户、支付产品、渠道订单号或请求号。保存实际选择的注册键。超时后沿用原键和账户追查，避免重新选路。退款按业务退款号单独幂等。

| 渠道 | 兼容字段及历史数据 | 新接入和回填规则 |
| --- | --- | --- |
| MoMo | 建单的旧 `ProviderTransactionId` 是请求号，可能是纯数字 | 以 `Identifiers.ProviderOrderId` 查单。创建时可以用单次尝试号作为渠道订单号。仅从确认成功的查询或可信通知提取 `Identifiers.ProviderTransactionId` 用于退款。只有请求号的历史记录需先找回订单号并查单 |
| ZaloPay | 旧 `MerchantOrderId` 表示 `app_trans_id`，建单的旧流水字段可能是令牌。旧退款结果的 `MerchantRefundId` 表示 `m_refund_id` | 新链路保存 `Identifiers.MerchantOrderId` 和 `Identifiers.ProviderOrderId`。查单传入 `Payment` 或 `ProviderOrderId`。支付令牌留在 `NextAction.ClientSecret`，`zp_trans_id` 从成功查单或可信回调取得。旧退款号可直接用于退款查询 |
| Airwallex | 旧流水字段是 PaymentIntent ID | 保存为 `ProviderOrderId`。首次建单前生成并持久化 UUID 作为 `ProviderRequestId`。当前预览版遇到超时先按原绑定和商户订单号补查，拿到意图编号后按该编号查询。平台账户使用注册配置或宿主授权的强类型选项，后续请求传回原 `Payment` |

旧入口继续接受历史字段。只有旧字段时，SDK 无法分辨纯数字请求号和真实流水。传入新的 `Payment` 对象后，越南渠道退款要求其中已有真实成交流水。收到只有渠道订单号的通知时，宿主必须按保存的映射查找业务订单。不要从令牌、日期前缀或请求号猜测业务归属。

- `Currency` 对内置代码检查小数位。自定义币种继续允许 0 到 28 位，精度参与相等性和哈希。迁移时重建相关字典，并按订单冻结精度。传统构造保留中点远离零的行为。对原始输入使用 `Money.FromMajorExact` 拒绝超精度金额。
- 收款和退款要求有效币种及正金额。MoMo 和 ZaloPay 只收 VND。按签约限额配置 ZaloPay 的支付和退款上下限。宿主仍需校验原单、币种和并发可退余额，尤其是只传金额数值的 Airwallex 退款。
- ZaloPay 提交受理返回 `Pending`。发送前调用 `PrepareRefundAsync`，将返回的 `ProviderRefundRequestId`和业务退款号、原支付标识、商户、金额、额度占用一起落库。首次提交传 `ProviderRefundRequestId`。跨日查询仍传原值。只有查询确认成功才记退款完成，只有确定失败才释放额度。未知码、处理中、无记录及通信失败保留占用并安排复核。查询无结算金额时不回填申请金额。
- 业务拒绝读取统一状态和渠道原码。协议异常是 `PaymentProtocolException`，兼容 `PaymentApiException`。后者的 `ProviderErrorCode` 区分 `TIMEOUT`、`NETWORK_ERROR`、`HTTP_ERROR` 和 `INVALID_RESPONSE`。主动取消透传 `OperationCanceledException`。已经发出的请求即使本地取消也可能已经生效。

### 商户、回调和产品

- 每个商户和环境分配不同的 `PaymentProviderKey`。键不区分大小写，空键或重复键会在网关构造时失败。配置在注册时复制。更换凭据时重建注册实例，以更换实例内的令牌缓存。
- 同渠道多商户的回调地址由服务端绑定注册键。自动识别遇到多个候选会拒绝。按环境、商户键和稳定事件标识去重。MoMo 的事件标识现在包含请求号及结果码，历史去重表需核对旧请求号记录和已完成状态。验签后核对订单、金额、币种及交易号，将去重、状态更新和履约任务写入同一个事务。终态与新结果冲突时保留审计记录并复核。
- Airwallex 仅用支付 API 可关闭回调。升级至当前预览版时，启用验签须配置订阅密钥、正数时间容差和预期账户。配置 `WebhookAccountId` 校验订阅账户，否则回退到绑定的代收账户。注入 `UtcNow` 可测试边界。用签名头的投递时间校验窗口，并按原事件 ID 去重。灰度前校准服务器时钟，验证自动重试和人工重投。本 SDK 没有为所有商户统一指定五分钟容差。
- 支付专用回调接口收到有效退款或不支持的事件会抛出 `NonPaymentWebhookException`。订阅多种事件的实例使用 `IWebhookNotificationProvider` 分类。退款事件按原支付编号及退款流水更新退款。已验签且不支持的事件记录后按协议确认。
- 路由先筛选再按优先级数值升序、注册键顺序选择。多环境或同渠道多商户有歧义时需指定范围。展示列表中的 `RequiresExplicitProvider` 表示必须指定商户。Airwallex 静态目录默认仅列卡，可通过 `CheckoutMethodCodes` 限制收银台产品。动态方式以实时查询结果为准。客户端须将 `NextAction.PaymentMethodCode` 传给收银台。
- MoMo 和 ZaloPay 的国际卡、国内卡分别使用 `EnableInternationalCard`、`EnableDomesticCard`。MoMo 的默认请求类型也可显式启用对应产品。ATM 卡归类为卡支付。ZaloPay 网关会在签名前合并回跳地址和支付选项。只有商户已签约并通过沙箱验证后才打开旧 `CC`、`ATM` 的 `EnableLegacyCardBankCodes`。
- DI 使用短生命周期命名客户端。独立构建器在 .NET 8 使用两分钟的池内连接生命周期。.NET Framework 端点的 `ConnectionLeaseTimeout` 由宿主评估。诊断钩子仅提供服务源地址及关联号、耗时、状态等摘要。异常中的原始响应可能含敏感信息，避免直接记录。

### 验证与回退

[宿主示例](samples/Host/ZaloPayHost.cs) 使用 SQLite 演示单商户 VND 交易。数据库代码只由测试项目引用。线上需由业务方运行查单调度、复核队列和幂等履约消费者。示例不包含生产数据库迁移、真实商户数据回填和渠道凭据。

放量前在各商户沙箱跑通支付、部分及全额退款、延迟回调、跨日追查及账户隔离。跟踪关联失败率、回调拒绝率、待确认时长及去重冲突。回退时先停新建单，继续用原注册键处理旧交易，保留新增标识、退款占用和去重记录。确认旧程序能处理灰度期间的退款状态再切换。

## 协议与测试依据

- [Airwallex 意图列表](https://www.airwallex.com/docs/api/payments/payment_intents/list)、[账户登录](https://www.airwallex.com/docs/developer-tools/api/manage-api-keys)和[沙箱地址](https://www.airwallex.com/docs/developer-tools/sandbox-environment)对应 [AirwallexLookupTests](tests/GlobalPay.UnitTests/AirwallexLookupTests.cs) 与 [AirwallexLoginAccountTests](tests/GlobalPay.UnitTests/AirwallexLoginAccountTests.cs)。

- [Airwallex 部分扣款](https://www.airwallex.com/docs/payments/payment-methods/global/klarna/desktopmobile-website-browser-klarna)和[退款读取](https://www.airwallex.com/docs/api/payments/refunds/create)对应 `AirwallexAmountTests` 和 `AirwallexRefundQueryTests`。
- [MoMo 确认与取消](https://developers.momo.vn/v3/docs/payment/api/payment-api/confirm/)和[退款查询](https://developers.momo.vn/v3/docs/payment/api/payment-api/refund/)对应 `MomoConfirmationTests` 和 `MomoRefundQueryTests`。
- [MoMo 状态码](https://developers.momo.vn/v3/docs/payment/api/result-handling/resultcode/)、[查单](https://developers.momo.vn/v3/docs/payment/api/payment-api/query/)和[退款](https://developers.momo.vn/v3/docs/payment/api/payment-api/refund/)对应 `MomoProtocolTests`。
- [ZaloPay 建单](https://docs.zalopay.vn/docs/specs/order-create/)、[退款](https://docs.zalopay.vn/docs/specs/order-refund/)、[退款查询](https://docs.zalopay.vn/docs/specs/order-query-refund/)和[子状态码](https://docs.zalopay.vn/docs/developer-tools/knowledge-base/status-codes/)对应 `ZaloPayMethodsTests` 和 `ZaloPayRefundTests`。
- [Airwallex 投递规则](https://www.airwallex.com/docs/developer-tools/webhooks/webhooks-overview)、[支付意图与事件](https://www.airwallex.com/docs/api/payments/payment_intents)、[通知报文](https://www.airwallex.com/docs/developer-tools/webhooks/listen-for-webhook-events#webhook-payload)、[平台代收](https://www.airwallex.com/docs/payments-for-platforms/airwallex-gateway/process-payments-and-manage-funds/collect-payments-on-behalf-of-connected-accounts)和[配置分页](https://www.airwallex.com/docs/api/payments/config/payment_method_types)对应账户、回调及分页测试。
- [固定摘要向量](tests/GlobalPay.UnitTests/OfficialSignatureAndMoneyTests.cs)用 Node.js 的 HMAC-SHA256 独立计算，保留原字段拼接断言。示例密钥和离线报文仅用于测试。
