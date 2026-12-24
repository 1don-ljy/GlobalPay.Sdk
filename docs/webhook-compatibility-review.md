# Webhook 方案评审 · 平台差异、兼容性与实施顺序

**适用范围**　原评审日期为 2026-12-13，基线 `0741cbc`（2.0.0），订阅扩展 `a74e9cb`。第 4 节的 18 项检查和第 5 节的 129 项测试是历史记录。下面列出升级到 2.1 预览版时需要复核的行为。接入步骤见[回调架构](webhook-architecture.md)和[迁移指南](../MIGRATION.md)。

## 2.1 预览版复核

| 检查点 | 现行规则 | 验证依据 |
| --- | --- | --- |
| Airwallex 订单地址 | 建单不接受 `NotifyUrl`。保留买家回跳 `ReturnUrl`。迁移时删除通用模板里的通知地址 | [渠道实现](../src/GlobalPay.Providers.Airwallex/AirwallexPaymentProvider.cs) |
| 管理和验签 | 两类服务可以省略支付密钥。管理需要显式注册、管理凭据和活跃商户。验签需要订阅密钥、预期账户及正时间容差 | [订阅测试](../tests/GlobalPay.UnitTests/AirwallexSubscriptionTests.cs) |
| 账户归属 | 外层事件账户与对象代收账户分别核对。跨账户支付事件必须有匹配的 `connected_account_id`。退款也可由对象的 `account_id` 证明。多个字段同时出现时逐一核对 | [签名与账户测试](../tests/GlobalPay.UnitTests/AirwallexWebhookTests.cs) |
| 可履约状态 | Airwallex 成功意图还需足额实扣。MoMo 的授权 IPN 不产生手动确认凭据。ZaloPay 验签后按原 `app_trans_id` 和已确认交易号核对 | [实扣测试](../tests/GlobalPay.UnitTests/AirwallexAmountTests.cs)、[授权测试](../tests/GlobalPay.UnitTests/MomoConfirmationTests.cs)、[渠道测试](../tests/GlobalPay.UnitTests/ZaloPayOrderTests.cs) |
| 接口边界 | 一次验证只处理一个原绑定。SDK 未提供验签后自动选择多商户的入口，仍由宿主确认授权、持久化、去重和应答 | [网关入口](../src/GlobalPay.Core/Gateway/PaymentGateway.cs) |

## 1. 评审结论

**SDK 范围内的 P1 和 P2 已完成本地验证。** 现有五个包支持按绑定验签、通知解析和 Airwallex 订阅 API。调用方保留自己的 HTTP 入口和业务流程。使用协议功能无需启动 Web 服务、连接订单库或部署后台任务。

| 决策 | 评审意见 | 对使用者的影响 |
| --- | --- | --- |
| 交易服务继续注入一个 `IPaymentGateway` | 通过 | 保留 2.0 已有调用。收银台不必知道订阅 ID、密钥或渠道应答格式 |
| 每笔订单统一设置 `NotifyUrl` | 不通过 | Airwallex 在 2.1 拒绝这个字段，外部 MoMo、ZaloPay 会拒绝不同地址。统一使用原单的业务接收方 |
| 所有平台都实现同一套订阅增删改查 | 不通过 | 订单通知、手工后台设置和 API 订阅的可执行操作不同。配置页面按能力与权限展示 |
| SDK 提供 Controller、自动挂载路由或新增 ASP.NET Core 包 | 不纳入 | 客户复用现有 HTTP 入口。仓库可提供独立示例，同一处理函数可以服务多个商户 |
| SDK 要求实现收件箱、订单仓储或事件分发接口 | 不纳入 | 调用方沿用自己的幂等和持久化方案，不增加接入依赖 |
| 在交易网关上公开任意远程订阅写入 | 不通过 | 回调地址变更会重定向后续事件。仅商户后台和获授权的配置任务持有管理凭据 |
| 同一 URL 下遍历全库密钥直至验签成功 | 不通过 | 请求成本随商户数量增长，还会混淆共用密钥、同名账户和跨租户归属 |
| 配置就绪检查、巡检、补查和自动恢复 | 调用方决策 | SDK 提供显式查询能力。启动、收款、验签均不触发订阅变更 |

## 2. 九个平台揭示的差异

这里比较指定产品的公开协议。平台可以同时支持多种模式。只有前三个渠道已在本仓库实现，其他六个用于检查设计的扩展边界。

### 2.1 当前三个渠道

| 产品 | 地址与管理方式 | 身份与验签 | 成功应答及补偿 |
| --- | --- | --- | --- |
| Airwallex PaymentIntent | [建单](https://www.airwallex.com/docs/api/payments/payment_intents/create)中的 `return_url` 用于[买家回跳](https://www.airwallex.com/docs/payments/integration-options/web-checkout/drop-in-element/guest-user-checkout)。[独立订阅 API](https://www.airwallex.com/docs/api/webhooks/webhooks)支持创建、读取、列表、更新地址、删除 | 按[订阅密钥](https://www.airwallex.com/docs/developer-tools/webhooks/webhooks-overview)验证时间戳与原始正文，检查投递时间，再核对账户。[投递文档](https://www.airwallex.com/docs/developer-tools/webhooks/listen-for-webhook-events#webhook-payload)使用 `account_id`，SDK 还兼容 `accountId` | 返回 HTTP 200。处理重复、乱序和延迟事件。退款受理与最终结算分别记账，[退款状态说明](https://www.airwallex.com/docs/payments/payment-operations/manage-payments/refunds) |
| MoMo 钱包支付 | [建单](https://developers.momo.vn/v3/docs/payment/api/wallet/onetime/)时传 `ipnUrl`，`redirectUrl` 用于页面跳转 | 核对约定字段签名、`partnerCode`、渠道订单号、金额和结果码。退款使用已确认的交易流水 | [IPN 规范](https://developers.momo.vn/v3/docs/payment/api/result-handling/notification/)要求 15 秒内 HTTP 204 且无正文。避免在入口同步调用下游系统 |
| ZaloPay 建单 | [订单接口](https://docs.zalopay.vn/docs/specs/order-create/)允许传 `callback_url`，省略时平台可使用应用默认值。`redirecturl` 在 `embed_data` 内 | 按[回调协议](https://docs.zalopay.vn/docs/specs/callback-api/)核验 `data` 字符串的 MAC，再读内层 `app_id` 和交易标识 | 当前 SDK 建议 HTTP 200，JSON 中 `return_code = 1` 表示成功。支付通知不代表退款完成，使用原 `m_refund_id` [查询退款](https://docs.zalopay.vn/docs/specs/order-query-refund/) |

在上述 MoMo 和 ZaloPay 产品的公开资料中未确认与 Airwallex 等价的远程订阅管理接口。首期按订单和已配置默认值处理，不推断其他合同或产品一概不支持。Airwallex [控制台文档](https://www.airwallex.com/docs/developer-tools/webhooks/listen-for-webhook-events)说明可以选择多个账户。具体账户是否能被同一份 API 订阅覆盖，需要核实组织关系、权限和 API 版本。

### 2.2 其他平台会怎样改变设计

| 官方资料 | 具体差异 | 对方案的约束 |
| --- | --- | --- |
| [Mercado Pago · Checkout API](https://www.mercadopago.com.br/developers/en/docs/checkout-api-payments/additional-content/your-integrations/notifications/webhooks?scope=prod) | 允许应用默认设置和创建支付时指定地址。该产品以支付时指定的地址优先，Point 有不同限制 | 必须记录优先级和产品例外。不能假设两个地址一定都收到通知 |
| [Mollie · 旧式与新式通知](https://docs.mollie.com/reference/webhooks-new) | 旧式按请求传 `webhookUrl`，收到的可能只有对象 ID。新一代提供独立订阅和签名机制 | 将“需要查单”单独建模。资源 ID 可多次出现，不能把首次通知等同于支付成功 |
| [Stripe Connect](https://docs.stripe.com/connect/webhooks?accounts-namespace=v1) 与[事件目的地](https://docs.stripe.com/events/how-events-work) | Connect 的账户事件可携带顶层 `account`。生产接收入口还可能收到测试事件。另有事件快照、简要事件、Amazon EventBridge 和 Azure Event Grid | 验证后检查账户与 `livemode`，不能只凭域名选环境。HTTP、事件总线和补查共享后续业务逻辑 |
| [PayPal · 应用订阅](https://developer.paypal.com/api/rest/webhooks/)与[验证方式](https://developer.paypal.com/api/rest/webhooks/rest/) | 通知与应用关联。验证需要对应的 Webhook ID，可本地验证或调用平台验签服务 | 存储远程订阅 ID 和应用归属。验签可能发生网络 I/O，明确超时和可重试状态 |
| [微信支付 API v3 官方 SDK](https://github.com/wechatpay-apiv3/wechatpay-java) | 回调带签名相关请求头，业务资源还要使用 API v3 密钥解密 | 把平台验签材料和商户解密材料分开。必须能在读到业务字段之前定位解密配置 |
| [Adyen · 签名规则](https://docs.adyen.com/development-resources/webhooks/secure-webhooks/verify-hmac-signatures/)与[通知结构](https://docs.adyen.com/development-resources/webhooks/webhook-types/) | 标准通知的 HMAC 可位于条目中，某些其他类型放在头部。JSON/HTTP POST 为单条，SOAP 可能批量 | 将“接收一次投递”和“处理一条事件”分开。批量协议需定义整批应答、单项持久化和重复投递规则 |

**关键推论。** URL 从哪里来、订阅由谁管理、如何选密钥、通知是否足够确认状态、如何应答，分别是独立问题。一个渠道适配器可以在不同产品上给出不同答案。第一阶段无需实现表中其他六家的协议。

## 3. 对 2.0 各层的影响

| 层次 | 现状与缺口 | 建议变更 | 影响 |
| --- | --- | --- | --- |
| [IPaymentGateway](../src/GlobalPay.Core/Abstractions/IPaymentGateway.cs) | 已提供按绑定验证和受控操作。调用方要先知道绑定 | 不加必实现成员，支付、查询、退款及已知绑定验签保持签名。新接收入口在网关外组合 | 低 |
| [PaymentBinding](../src/GlobalPay.Core/Merchants/PaymentBinding.cs) 与订单模型 | 绑定有注册和主体身份，用于历史订单和缓存校验 | 不把订阅、密钥版本、路径、业务目的地加入绑定相等性。宿主按原单关联这些数据 | SDK 低，宿主中 |
| [商户解析器](../src/GlobalPay.Core/Merchants/PaymentProviderResolver.cs)与[缓存](../src/GlobalPay.Core/Merchants/VersionedProviderCache.cs) | 目录仅列可接新单的注册。通知允许清算，已撤销阻断 | 沿用原绑定的状态校验。调用方维护入口到绑定的映射，SDK 不按路由或订单号搜索商户 | 低 |
| [配置 Store](../src/GlobalPay.Core/Merchants/PaymentConfiguration.cs) 与 [DI](../src/GlobalPay.Extensions.DependencyInjection/ScopedConfigurationStore.cs) | Store 按商户只读，DI 为外部读取创建作用域 | 维持现有契约，客户自行管理配置写入。注册或构建网关时不新增外部调用 | 低 |
| [通知模型](../src/GlobalPay.Core/Models/WebhookNotification.cs)与[原始输入](../src/GlobalPay.Core/Models/PaymentContracts.cs) | `WebhookNotification` 单条。仅 `WebhookEvent` 含推荐应答。请求头和查询参数是单值字典 | 保留旧模型。先明确各渠道、各类事件的应答格式，协议有需要时才增加普通数据类型。HTTP 请求和响应对象留在调用方 | 低 |
| [Airwallex](../src/GlobalPay.Providers.Airwallex/AirwallexWebhooks.cs) | 每份 Options 一份密钥，按配置核对 `WebhookAccountId ?? OnBehalfOfAccountId`。已有支付、退款、未知通知三类 | 复用现有单绑定验签。订阅 API 独立授权，多账户订阅验证器另行评审。争议类型需新增专用处理后才启用 | 中 |
| [MoMo](../src/GlobalPay.Providers.Momo/MomoPaymentProvider.cs) 与 [ZaloPay](../src/GlobalPay.Providers.ZaloPay/ZaloPayPaymentProvider.cs) | 固定来源支持请求覆盖。外部来源建单要求配置 HTTPS 默认地址且不允许不同值 | 默认沿用固定地址，保留原协议签名和渠道应答。需要放开多地址时另做授权白名单和版本检查 | 低 |
| [宿主示例](../samples/Host/ZaloPayHost.cs)与实际部署 | 已演示单商户回调、去重和事务 | 只提供接入参考。是否使用端点表、收件箱、补查调度和二次投递由客户决定 | SDK 无新增依赖，宿主按需评估 |

### 3.1 保持兼容的具体做法

1. **隔离管理权限。** [交易网关](../src/GlobalPay.Core/Gateway/PaymentGateway.cs)的 `ExecuteAsync` 根据操作对象、渠道与商户状态执行，未表达后台操作者、订阅所有者和独立管理凭据。回调地址变更会影响后续事件的投递。建议由调用方授权后显式调用 Airwallex 渠道包的订阅 API。认领、差异比较、自动修复、审批及审计都留在调用方。
2. **限制接口增长。** 固定商户不必部署管理服务，调用方和第三方 Provider 不用实现空方法。不要给 `IPaymentGateway`、`IPaymentProvider`、`IPaymentConfigurationStore` 追加抽象成员，也不依赖默认接口实现跨越三个目标框架。[.NET 兼容性规则](https://learn.microsoft.com/en-us/dotnet/core/compatibility/library-change-rules)及 [CP0006](https://learn.microsoft.com/en-us/dotnet/fundamentals/apicompat/diagnostic-ids)说明相关风险。
3. **迁移订单地址。** 第 4 节的 2.0 实验确认 Airwallex 会忽略 `NotifyUrl`。当时建议由宿主提前拦截。2.1 预览版已经在 SDK 内拒绝该字段。外部 MoMo、ZaloPay 仍然要求固定的受信任地址。
4. **保护商户状态。** 不用 `ListRegistrationsAsync` 或当前默认路由推断历史回调归属。单独的接收服务若绕开网关，必须核对与原绑定完全相同的权威注册及最新状态，不能只读端点表。正数 `MetadataLifetime` 会造成可见延迟。紧急撤销依赖权威状态和多节点失效，无法满足时停止该入口并补查。密钥轮换或订阅换代不得改变旧订单的绑定。
5. **控制依赖。** 维持五包。渠道包实现协议，Core 保持无渠道依赖，DI 仅做组合。受控出站请求复用 `IPaymentHttpTransport`，DTO 用源生成元数据。三个目标框架不增加 ASP.NET Core、ORM 或队列依赖。HTTP 接入示例只引用 SDK，SDK 不引用示例。
6. **保护旧宿主。** `VerifyNotificationAsync` 仍然返回单个已验证通知或抛出明确异常。需要认证查询的资源 ID 不得包装为支付成功。未知事件继续使用 `UnsupportedNotification`。引入新业务类型前核查现有模式匹配代码，避免旧代码把它归到支付履约分支。

### 3.2 调用方参考 · 从现有 Airwallex 配置迁移

当前的 [SQLite 商户示例](../samples/Host/SqliteAirwallexStore.cs)只演示交易凭据。它将 `EnableWebhooks` 设为 `false`，现有 `secret_ref` 指向调用 API 的密钥。直接沿用该表和加载逻辑无法验签。建议按以下顺序接入。

1. 对每个已有订阅核实所属环境、收款账户、事件集合和地址。为其保存独立的订阅密钥引用及版本，建立入口到完整绑定的唯一映射。管理凭据仅保存在有写权限的后台。
2. 在同一配置修订下加载对应的订阅密钥，显式设置 `EnableWebhooks = true`、`WebhookSecret`、预期 `WebhookAccountId` 和正数 `WebhookTimestampTolerance`。仅当确实代该账户交易时才设置 `OnBehalfOfAccountId`，不要为验签改变交易身份。
3. [固定配置](../src/GlobalPay.Providers.Airwallex/AirwallexOptions.cs)保留了仅提供密钥即可启用的旧行为。[外部配置](../src/GlobalPay.Providers.Airwallex/AirwallexConfiguration.cs)启用时还要求时间容差及预期账户。多商户迁移对两者执行同等的账户和时间核查，避免只验签而缺少账户限制。
4. 在接收服务核对实际签名、时间窗口、账户与订单，验证错误账户会被拒绝。通过后才标记入口就绪。数据库商户发布新修订并失效旧缓存，固定商户协调应用配置更新。迁移期间保留存量订单与路径映射。

### 3.3 一次回调中 SDK 的输入与输出

当前入口为 `VerifyNotificationAsync(binding, raw, ct)`。接入方可以保留原有 Controller、路由和数据库。沿用现有 `WebhookRawContext` 与 `WebhookNotification`，无需再注册业务 Handler。

| 环节 | 责任方 | 交付结果 |
| --- | --- | --- |
| 接收请求 | 调用方 | 确定唯一的 `PaymentBinding`，保留原始字节和必要请求头。关键头冲突或路径歧义时停止 |
| 验证与解析 | SDK | 按绑定加载配置，检查状态和渠道身份。通过后返回支付、退款或未知类型通知。验证失败抛出异常 |
| 业务确认 | 调用方 | 按原单核对账户、金额和状态，保证重复通知不会造成重复履约 |
| 生成应答 | SDK 提供协议说明，调用方实际应答 | 2.0 支付事件可读取 `RecommendedAckStatusCode` 和 `RecommendedAckBody`。退款和未知通知按第 2.1 节的渠道规则处理。可靠接收前不发送成功应答 |

调用方若需把业务事件转发到其他系统，应独立管理投递目的地、签名、重试和审计。涉及外部 HTTP 目标时参考 [OWASP 出站请求防护指南](https://cheatsheetseries.owasp.org/cheatsheets/Server_Side_Request_Forgery_Prevention_Cheat_Sheet.html)，限制域名、网络出口及重定向。

## 4. 2.0.0 原包实测与复核方式

在 Windows 上用 .NET 8 建立独立消费程序，引用五个本地 `2.0.0` 包，校验包文件哈希与本地源一致。复用[记录式 HTTP 处理器](../tests/GlobalPay.UnitTests/RecordedHttpMessageHandler.cs)和[测试商户存储](../tests/GlobalPay.UnitTests/TestMerchantStore.cs)，发送虚构订单与本地签名报文。**18 项检查全部通过**，结果描述 `0741cbc` 基线，包括需要改进的行为。

| 检查 | 操作与观察 |
| --- | --- |
| 01、18 | 仅外部来源初始化无密钥加载、无渠道调用。执行全部交易与通知后，远程订阅请求仍为零 |
| 02 | 同时传回跳地址和通知地址，Airwallex 的创建报文有 `return_url`，不含传入的通知地址 |
| 03–04 | 两个固定越南商户逐笔覆盖，MoMo JSON 的 `ipnUrl` 与 ZaloPay 表单的 `callback_url` 均使用请求值 |
| 05–09 | 两个动态商户传另一地址均在出站前拒绝，HTTP 请求数不变。省略时均发送已配置的固定地址 |
| 10–13 | 同一合法报文两次均返回事件。另一个订阅密钥被拒，正确密钥签发的其他账户报文也被拒。未建模的争议事件返回 `UnsupportedNotification` |
| 14–17 | 同一商户提高版本、切换密钥并进入 `Draining`。按键读取不再返回可用注册，原绑定可以新密钥验签，旧密钥不再可用。再提高版本并撤销后，原绑定验签也被拒 |

另将[设计文档](webhook-architecture.md)当时的两段 C# 分文件编译并执行。两个并发调用竞争同一内存预留，只发出一次模拟建单。ZaloPay 编号在预留前生成，重复的签名通知由宿主测试集合去重，错误签名被拒绝。内存预留仅用于验证调用时序，未验证真实数据库的跨节点并发。

可从仓库的 [Airwallex 动态测试](../tests/GlobalPay.UnitTests/DynamicAirwallexTests.cs)、[回调测试](../tests/GlobalPay.UnitTests/AirwallexWebhookTests.cs)、[MoMo 测试](../tests/GlobalPay.UnitTests/DynamicMomoTests.cs)、[ZaloPay 测试](../tests/GlobalPay.UnitTests/DynamicZaloPayTests.cs)和[宿主恢复测试](../tests/GlobalPay.UnitTests/HostLifecycleTests.cs)复核相关行为。上表为单独实验，未加入仓库单元测试计数。

## 5. SDK 实施范围与验收

P1 与 P2 可独立采用。客户可以沿用平台控制台管理订阅，也可以在授权管理服务中使用显式的订阅 API。两种方式都无需引入新的 Web 框架或更换现有 Controller。

| 阶段 | SDK 范围 | SDK 验收依据 | 调用方按需安排 |
| --- | --- | --- | --- |
| P0 · 现状核对 | 记录 2.0 的入口、地址规则、状态校验和应答能力 | 第 4 节的基线行为可复核 | 盘点现有地址、授权账户及密钥归属 |
| P1 · 现有通知协议 | 复用按绑定验签，完善三渠道的应答说明、调用示例和协议测试 | 无 Web 宿主也能验证正常与异常报文。支付、退款、未知类型可区分，旧调用兼容 | 自有入口、按原单去重、业务处理与对账 |
| P2 · Airwallex 订阅 API | 在渠道包内按独立管理权限显式创建、读取、分页列举、更新 URL 和删除 | 模拟验证请求号、权限错误、分页、超时与错误映射。除显式调用外没有订阅写入，未知结果不盲目重建 | 认领存量、授权、保存密钥、巡检、处理超时和变更审批 |
| P3 · 共享订阅（另行评审） | 仅评估从指定订阅的原始报文中验证并提取账户身份 | 不能接受冲突身份或把一个商户的验证结果套到另一商户。2.0 单绑定路径保持原义 | 账户授权映射、订阅切换、跨代去重与回滚 |

**订阅扩展阶段的验证结果。** [订阅测试](../tests/GlobalPay.UnitTests/AirwallexSubscriptionTests.cs)验证五个远程操作、分页编码、账户与令牌隔离、凭据轮换、错误处理和禁用规则。[协议测试](../tests/GlobalPay.UnitTests/GatewayRoutingSniffingAndEndToEndTests.cs)核对三种应答。共 129 项单元测试通过，全部使用模拟环境。普通发布、全裁剪与 Native AOT 的 [win-x64 程序](../tests/GlobalPay.AotSmokeTest/Program.cs)均实际执行了五个订阅操作。

[包脚本](../eng/Verify-Packages.ps1)在该轮验证中使用 `-V2Baseline 0741cbc` 对三个目标框架做 API 兼容性检查。[NuGet 消费程序](../tests/GlobalPay.PackageConsumer/Program.cs)覆盖新 API，原 2.0.0 消费程序替换 DLL 后在 `net462` 和 `net8.0` 均运行通过。 当前默认对照提交为 `5ad9591`，复核早期基线时再显式指定 `0741cbc`。

### 调用方上线演练参考

以下是调用方在部署回调服务时可验证的场景。使用平台控制台维护订阅的客户可以跳过自动管理相关演练。

- **身份错配。** 同注册键跨租户或环境，A 的签名发送到 B 的路径。另测两账户使用相同密钥但身份不符、同账户不同订阅、两个账户别名冲突。结果应为零笔错误更新，且无全库密钥扫描。
- **并发与崩溃。** 两节点同时创建，远端已成功但本地尚未收到响应，写入后进程崩溃，旧租约任务迟到。只允许一个有效主订阅，所有不确定结果进入核对。
- **交易一致性。** 通知先于支付响应、退款先受理后失败、乱序到达、查单与回调并发、两次不同事件表示同一笔支付。成功订单不降级，可退额度和履约动作只更新一次。
- **协议与持久化。** 验签前修改一个字节、缺少关键头、数据库写入失败、应答丢失、消费者重复领取。按各渠道规则重试或补查。未认证信号不得触发履约。ZaloPay 的支付回调与退款查询分别验收。
- **回滚。** 暂停自动变更，保留已获授权的旧路径与原单归属。恢复旧接收服务时复用原去重记录，避免重复履约。禁止重新使用已撤销的密钥。

**验证边界。** 未连接真实账户或操作远程订阅。账户权限、事件覆盖范围、回调字段、重投及密钥切换窗口仍须在获授权的环境验收。
