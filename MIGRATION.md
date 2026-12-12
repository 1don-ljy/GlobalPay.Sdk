# GlobalPay SDK 升级说明

适用于从 `6fd5c4f` 升级的宿主。五个 SDK 包的依赖方向及目标框架不变。建议五个包一起升级。先扩展业务存储并部署支持退款待确认的处理逻辑，再为各商户逐步放量。

## 交易和退款

业务订单可以有多次支付尝试。每次尝试首次出站前先保存环境、商户注册键、业务订单号、尝试号、金额、币种与精度、代收账户、支付产品、渠道订单号或请求号。保存实际选择的注册键。超时后沿用原键和账户追查，避免重新选路。退款按业务退款号单独幂等。

| 渠道 | 兼容字段及历史数据 | 新接入和回填规则 |
| --- | --- | --- |
| MoMo | 建单的旧 `ProviderTransactionId` 是请求号，可能是纯数字 | 以 `Identifiers.ProviderOrderId` 查单。创建时可以用单次尝试号作为渠道订单号。仅从确认成功的查询或可信通知提取 `Identifiers.ProviderTransactionId` 用于退款。只有请求号的历史记录需先找回订单号并查单 |
| ZaloPay | 旧 `MerchantOrderId` 表示 `app_trans_id`，建单的旧流水字段可能是令牌。旧退款结果的 `MerchantRefundId` 表示 `m_refund_id` | 新链路保存 `Identifiers.MerchantOrderId` 和 `Identifiers.ProviderOrderId`。查单传入 `Payment` 或 `ProviderOrderId`。支付令牌留在 `NextAction.ClientSecret`，`zp_trans_id` 从成功查单或可信回调取得。旧退款号可直接用于退款查询 |
| Airwallex | 旧流水字段是 PaymentIntent ID | 保存为 `ProviderOrderId`。首次建单前生成并持久化 UUID 作为 `ProviderRequestId`。超时后用原请求号及相同参数重试，拿到意图编号后按该编号查询。平台账户使用注册配置或宿主授权的强类型选项，后续请求传回原 `Payment` |

旧入口继续接受历史字段。只有旧字段时，SDK 无法分辨纯数字请求号和真实流水。传入新的 `Payment` 对象后，越南渠道退款要求其中已有真实成交流水。收到只有渠道订单号的通知时，宿主必须按保存的映射查找业务订单。不要从令牌、日期前缀或请求号猜测业务归属。

- `Currency` 对内置代码检查小数位。自定义币种继续允许 0 到 28 位，精度参与相等性和哈希。迁移时重建相关字典，并按订单冻结精度。传统构造保留中点远离零的行为。对原始输入使用 `Money.FromMajorExact` 拒绝超精度金额。
- 收款和退款要求有效币种及正金额。MoMo 和 ZaloPay 只收 VND。按签约限额配置 ZaloPay 的支付和退款上下限。宿主仍需校验原单、币种和并发可退余额，尤其是只传金额数值的 Airwallex 退款。
- ZaloPay 提交受理返回 `Pending`。发送前调用 `GenerateRefundRequestId`，将结果和业务退款号、原支付标识、商户、金额、额度占用一起落库。首次提交传 `ProviderRefundRequestId`。跨日查询仍传原值。只有查询确认成功才记退款完成，只有确定失败才释放额度。未知码、处理中、无记录及通信失败保留占用并安排复核。查询无结算金额时不回填申请金额。
- 业务拒绝读取统一状态和渠道原码。协议异常是 `PaymentProtocolException`，兼容 `PaymentApiException`。后者的 `ProviderErrorCode` 区分 `TIMEOUT`、`NETWORK_ERROR`、`HTTP_ERROR` 和 `INVALID_RESPONSE`。主动取消透传 `OperationCanceledException`。已经发出的请求即使本地取消也可能已经生效。

## 商户、回调和产品

- 每个商户和环境分配不同的 `PaymentProviderKey`。键不区分大小写，空键或重复键会在网关构造时失败。配置在注册时复制。更换凭据时重建注册实例，以更换实例内的令牌缓存。
- 同渠道多商户的回调地址由服务端绑定注册键。自动识别遇到多个候选会拒绝。按环境、商户键和稳定事件标识去重。MoMo 的事件标识现在包含请求号及结果码，历史去重表需核对旧请求号记录和已完成状态。验签后核对订单、金额、币种及交易号，将去重、状态更新和履约任务写入同一个事务。终态与新结果冲突时保留审计记录并复核。
- Airwallex 仅用支付 API 可关闭回调。显式设置 `EnableWebhooks = true` 时需配置订阅密钥和正数时间容差。旧配置只提供密钥仍可验签，未设置容差时不会做时间窗口拦截。配置 `WebhookAccountId` 校验订阅账户，否则回退到绑定的代收账户。两者都未设置时依赖商户专属订阅密钥和宿主核对。注入 `UtcNow` 可测试边界。用签名头的投递时间校验窗口，并按原事件 ID 去重。灰度前校准服务器时钟，验证自动重试和人工重投。本 SDK 没有为所有商户统一指定五分钟容差。
- 支付专用回调接口收到有效退款或不支持的事件会抛出 `NonPaymentWebhookException`。订阅多种事件的实例使用 `IWebhookNotificationProvider` 分类。退款事件按原支付编号及退款流水更新退款。已验签且不支持的事件记录后按协议确认。
- 路由先筛选再按优先级数值升序、注册键顺序选择。多环境或同渠道多商户有歧义时需指定范围。展示列表中的 `RequiresExplicitProvider` 表示必须指定商户。Airwallex 自动路由默认仅选卡，可通过 `CheckoutMethodCodes` 配置签约产品。动态方式以实时查询结果为准。客户端须将 `NextAction.PaymentMethodCode` 传给收银台。
- MoMo 和 ZaloPay 的国际卡、国内卡分别使用 `EnableInternationalCard`、`EnableDomesticCard`。MoMo 的默认请求类型也可显式启用对应产品。ATM 卡归类为卡支付。ZaloPay 网关会在签名前合并回跳地址和支付选项。只有商户已签约并通过沙箱验证后才打开旧 `CC`、`ATM` 的 `EnableLegacyCardBankCodes`。
- DI 使用短生命周期命名客户端。独立构建器在 .NET 8 使用两分钟的池内连接生命周期。.NET Framework 端点的 `ConnectionLeaseTimeout` 由宿主评估。诊断钩子仅提供服务源地址及关联号、耗时、状态等摘要。异常中的原始响应可能含敏感信息，避免直接记录。

## 验证与回退

[宿主示例](samples/Host/ZaloPayHost.cs) 使用 SQLite 演示单商户 VND 交易。数据库代码只由测试项目引用。线上需由业务方运行查单调度、复核队列和幂等履约消费者。示例不包含生产数据库迁移、真实商户数据回填和渠道凭据。

放量前在各商户沙箱跑通支付、部分及全额退款、延迟回调、跨日追查及账户隔离。跟踪关联失败率、回调拒绝率、待确认时长及去重冲突。回退时先停新建单，继续用原注册键处理旧交易，保留新增标识、退款占用和去重记录。确认旧程序能处理灰度期间的退款状态再切换。

## 协议与测试依据

- [MoMo 状态码](https://developers.momo.vn/v3/docs/payment/api/result-handling/resultcode/)、[查单](https://developers.momo.vn/v3/docs/payment/api/payment-api/query/)和[退款](https://developers.momo.vn/v3/docs/payment/api/payment-api/refund/)对应 `MomoProtocolTests`。
- [ZaloPay 建单](https://docs.zalopay.vn/docs/specs/order-create/)、[退款](https://docs.zalopay.vn/docs/specs/order-refund/)、[退款查询](https://docs.zalopay.vn/docs/specs/order-query-refund/)和[子状态码](https://docs.zalopay.vn/docs/developer-tools/knowledge-base/status-codes/)对应 `ZaloPayMethodsTests` 和 `ZaloPayRefundTests`。
- [Airwallex 投递规则](https://www.airwallex.com/docs/developer-tools/webhooks/webhooks-overview)、[支付及退款通知](https://www.airwallex.com/docs/developer-tools/webhooks/listen-for-webhook-events/online-payments)、[平台代收](https://www.airwallex.com/docs/payments-for-platforms/airwallex-gateway/process-payments-and-manage-funds/collect-payments-on-behalf-of-connected-accounts)和[配置分页](https://www.airwallex.com/docs/api/payments/config/payment_method_types)对应账户、回调及分页测试。
- [固定摘要向量](tests/GlobalPay.UnitTests/OfficialSignatureAndMoneyTests.cs)用 Node.js 的 HMAC-SHA256 独立计算，保留原字段拼接断言。示例密钥和离线报文仅用于测试。
