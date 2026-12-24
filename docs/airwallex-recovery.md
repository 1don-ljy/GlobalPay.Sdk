# Airwallex 建单超时后的补查与重启恢复

会员购买 100 HKD 的低消套餐，服务已向渠道提交 `LC_57001`，却没收到 PaymentIntent ID。保留原预留，先在原收款账户查找这笔支付。超时、取消和暂时查不到都不能证明建单失败。

## 出站前保存什么

1. 从服务端授权得到租户、环境和商户键，用 `ResolveBindingAsync` 准备请求。每次尝试使用独立、稳定的 `ProviderRequestId`。优先让同一账户下的每次尝试有唯一商户单号。
2. 在宿主事务内保存业务单、尝试号、完整绑定、原请求号、商品、应收金额及币种精度。把仍然允许发送的原始预留连同路由、配置版本和指纹一起保留。只允许一个执行者取得首次发送权。
3. 发送后保存返回的 `Identifiers`。Airwallex 意图 ID 存入 `ProviderOrderId`。请求号不能充当意图 ID。超时、取消或崩溃后，先还原[原单字段](../README.zh-CN.md#按字段恢复原单)，禁止按当前路由重新选择商户。

### 四个账户字段各自的用途

| 配置 | 来源和使用范围 |
| --- | --- |
| `AirwallexOptions.LoginAsAccountId` | 支付登录的 `x-login-as`。Ky 启用 `UseLoginAs` 时填写该收款账户的 Airwallex 账户 ID，否则留空。按[密钥授权方式](https://www.airwallex.com/docs/developer-tools/api/manage-api-keys)决定是否启用 |
| `OnBehalfOfAccountId` | 平台代收的 `x-on-behalf-of`，保存在 `PaymentBinding.AccountId` |
| `WebhookAccountId` | 核对验签后的外层事件账户。未指定时使用代收账户。只配置登录账户无法启用验签 |
| `AirwallexWebhookCredentials` 的构造参数 `loginAsAccountId` | 仅供订阅管理登录，管理密钥、令牌与支付分开 |

回调路由里的公开 GUID 只用于在服务端查找端点。先选定受信任绑定，验签原始字节，再核对事件和对象归属。自营账户应按真实订阅归属配置事件账户。平台代收另见[账户核对规则](webhook-architecture.md#airwallex-支付与退款账户核对)。

所有节点均须保存和还原 `PaymentBinding.LoginAsAccountId`。同一主体可提高版本轮换密钥。换登录账户或代收账户要新建注册，旧单继续使用原绑定。外部配置与副本的升级步骤见[迁移指南](../MIGRATION.md#升级-airwallex-登录与补查)。

## 查单与补查怎么选

使用 README 中的 [FindReservedPaymentAsync 示例](../README.zh-CN.md#建单中断后统一补查)，由 `gateway.FindPaymentAsync` 选择合适的查询路径。已接入早期预览版的项目按[迁移指南](../MIGRATION.md#接入三渠道统一补查)替换专用补查并重新编译。仅将从受信任存储恢复的参数传给网关。`Active` 和 `Draining` 可按原绑定补查，`Revoked` 拒绝。

| 本地证据或结果 | 处理 |
| --- | --- |
| 已知意图 ID | `FindPaymentAsync` 直接按 ID 查询，失败时不会转为商户单号搜索。也可继续调用 `QueryPaymentAsync` |
| 仅缺意图 ID | 调用 `FindPaymentAsync`，传原绑定与 `QueryPaymentRequest`。设置 `MerchantOrderId`、`ExpectedAmount` 和原 `Payment`。带尝试号时必须带原请求号。[渠道内部](../src/GlobalPay.Providers.Airwallex/AirwallexPaymentLookup.cs)执行搜索，网关复核结果并写回原绑定 |
| 明确空页且无后页 | 返回 `null`。原单保持待核对，按宿主对账计划稍后读取或交给运营 |
| 唯一记录且无后页 | 复用按 ID 查询的金额、币种、代收账户、实扣和状态映射。先核对业务单与尝试。用条件更新写入意图 ID，已有不同 ID 时暂停 |
| 多条或有后页 | `GlobalPayException.ProviderErrorCode` 为 `AIRWALLEX_PAYMENT_AMBIGUOUS`。即使其中一条请求号匹配也不自动选择 |
| 分页不完整、记录不匹配、原请求号与回传不同或缺少佐证 | `PaymentProtocolException`，错误码 `INVALID_RESPONSE`。保留原预留并核查渠道记录 |
| 请求超时、被取消、401、403 | 分别检查 `TIMEOUT`、调用方取消和 `PaymentApiException.HttpStatusCode`。401 只淘汰被拒绝的令牌。本次操作不会自动重放。日志只记脱敏编号和错误类别 |

[官方列表接口](https://www.airwallex.com/docs/api/payments/payment_intents/list)按编码后的 `merchant_order_id` 过滤。SDK 只发起一次列表读取，`page_size=2`，不翻页猜测。返回的 `items.request_id` 对应最近一次操作。即使只有一条结果，也可能无法核实建单时的请求号。这时应人工核对，不能删除已知的请求号绕过校验。对于没有尝试号和请求号的历史记录，SDK 允许只按商户单号查找，但不会把最近操作号写成建单号。若有多次本地尝试，宿主必须另外确认唯一归属。

## 业务核对与一次入账

从 `PaymentResult.Metadata` 和 `PaymentNotification.Payment.Metadata` 读取渠道返回的只读快照。缺失或 JSON null 表示没有提供，空对象表示提供了空集合。键名区分大小写。非字符串值、重复键和重复的元数据字段会导致协议异常。返回值不会用请求元数据补齐，默认 System.Text.Json 输出也不包含快照。按需显式持久化核对所需字段。

以下是 Ky 场景的宿主验收条件。SDK 不解释这些业务枚举。

| 类型 | 示例商户单号 | 核对通过后 |
| --- | --- | --- |
| `dye` | `DYE_57001` | 更新按次订单 |
| `recharge` | `RCH_57001` | 给原充值单入账 |
| `low_consume` | `LC_57001` | 低消入账，同时登记设备开通待办 |

- 两个字段都在时，用 `order_type` 和 `order_no` 核对商户单号以及原业务单。两个字段都缺失且明确允许旧格式时，才按历史前缀映射。仅有一项、未知类型或不一致时暂停入账。例如 `LC_57001` 配 `recharge` 必须拦截。
- 只有原商户、原尝试、原金额币种和业务归属都通过，且状态为 `Succeeded`、实扣足额，才可履约。应收 100 HKD、实扣 80 HKD 时统一状态为 `Pending`。保留预留，暂停履约。
- 主动查单、任务补查与重复通知要走同一个入账事务。以原业务单及绑定做条件更新，核对已关联的渠道单号。将流水与设备待办一并提交，按业务键保证唯一。回调事件 ID 去重无法覆盖同时发生的主动查单。设备执行方还须按待办键去重。

## 如何验证

[跨运行时测试](../tests/GlobalPay.AotSmokeTest/AirwallexRecoverySmoke.cs)用模拟 HTTP 验证三类业务、登录、超时、绑定恢复、查询和已签名通知。[独立进程测试](../tests/GlobalPay.UnitTests/MerchantProcessTests.cs)让创建端在模拟渠道接单后等待真实 HTTP 截止时间，重启后由补查与回调进程同时记账，再重启并重放通知。[测试宿主](../tests/GlobalPay.CacheNode/AirwallexWorker.cs)仅用一笔虚构订单验证事务效果。

切换前，用实际部署版本和授权[沙箱](https://www.airwallex.com/docs/developer-tools/sandbox-environment)分别测试 A、B 账户共用密钥、真实订单列表字段、真实签名通知及支付权限。低消场景至少各跑一次正常付款与响应丢失，查验 Ky 数据库中渠道单号、唯一入账和设备待办。核对旧单兼容与人工复核入口后再替换原有代码。
