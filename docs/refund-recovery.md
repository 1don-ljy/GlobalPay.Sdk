# 退款准备、提交与重启恢复

三渠道共用 [PrepareRefundAsync](../src/GlobalPay.Core/Gateway/RefundPreparation.cs)、`RefundAsync` 和 `QueryRefundAsync`。业务服务从已授权的原支付记录恢复 `PaymentBinding` 和 `PaymentIdentifiers`，按商户及业务退款号查找已有预留。已有预留直接核对原请求。完整调用见[中文示例](../README.zh-CN.md#退款与跨日查询)。

```mermaid
flowchart TD
    lookup["按原绑定和业务退款号查预留"] -->|新退款| prepare["PrepareRefundAsync · 本地校验和取号"]
    prepare --> reserve{"原子占用余额并保存编号"}
    reserve -->|首次提交事务成功| submit["RefundAsync · 重新核对原商户"]
    reserve -->|唯一键冲突| saved["核对已保存的原单、金额和处理状态"]
    lookup -->|已有记录| saved
    submit -->|受理、超时或取消| saved
    saved -->|同一退款号对应不同付款或金额| reject["拒绝本次请求，保留原预留"]
    saved -->|已标记 Review| review["保留原记录，暂停自动处理"]
    saved -->|同一请求需要对账| read["QueryRefundAsync 或已验签退款通知"]
    submit -->|响应矛盾| review
    read -->|与预留或已有终态矛盾| review
    submit -->|明确终态且无冲突| finish["按原预留幂等更新账务"]
    read -->|明确终态且无冲突| finish
    read -->|无新结论或查询超时| wait["保留原状态和已有占用，安排下一次对账"]
```

## 准备和提交的边界

1. **准备。** 原绑定可以处于 `Active` 或 `Draining`。网关核对注册、环境、商户、登录账户、代收账户和已有绑定，拒绝撤销与标识冲突。网关解析一次商户配置，渠道只进行本地校验和取号。准备可能访问宿主的配置存储，不登录支付渠道，也不发起退款。返回的请求仅补齐 `Binding` 和 `ProviderRefundRequestId`。
2. **预留。** 核对原支付成功状态、实际到账金额、币种和剩余可退余额。用同一数据库事务占用余额、写入唯一业务退款号和请求号。并发请求即使都通过准备，也只有首次提交预留事务的一方可以发送。相同业务退款号对应不同付款或金额时停止处理。
3. **提交。** 用原绑定和已保存请求调用 `RefundAsync`。提交会再次校验商户状态和渠道限制。准备结果不保证提交时仍有权限。宿主应区分尚未发送与已尝试发送，无法判断是否出站时按待核对处理。
4. **恢复。** 保存原绑定、原付款标识、业务订单号、业务退款号、渠道退款请求号、已知渠道退款流水、金额币种及精度、产品和处理状态。提交超时、进程中断或调用方取消后，不自动重发或换号。使用新的取消令牌和原编号查询。查退不应从本次默认配置推断旧单账户。

## 三个渠道如何确定编号

| 渠道 | 原支付凭据与退款请求号 | 超时后如何核对 |
| --- | --- | --- |
| [Airwallex](../src/GlobalPay.Providers.Airwallex/AirwallexPaymentProvider.cs) | `Payment.ProviderOrderId` 是原意图 ID。优先沿用显式请求号，其次为幂等键，最后用商户退款号。仅配置通知的商户不能准备支付退款 | 查退需要 `ProviderRefundId`。没有该编号时先从已验签退款通知或商户后台核对账户、原意图、退款标识和金额，不能把请求号当作退款 ID |
| [MoMo](../src/GlobalPay.Providers.Momo/MomoPaymentProvider.cs) | `Payment.ProviderTransactionId` 必须是已确认的 transId。按原产品检查 VND 金额。请求号优先级同 Airwallex，业务退款号不能复用原支付订单号 | 用原业务退款号查匹配明细。查退报文本身使用新的查询请求号。未找到匹配明细时保留占用 |
| [ZaloPay](../src/GlobalPay.Providers.ZaloPay/ZaloPayPaymentProvider.cs) | 使用已确认的 zp_trans_id。优先用 `ProviderRefundRequestId` 或 `IdempotencyKey`，缺失时按越南日期、应用号和业务退款号生成 `m_refund_id`，用同一时刻校验 | 受理只代表待确认。跨日查退复用原编号。旧日期不能作为当天新提交，禁止为已预留的退款重新取号 |

显式请求号与幂等键都存在时必须完全一致。新接入传类型化原付款标识。兼容入口允许在未传 `Payment` 时使用旧字段，调用方必须先核实来源。传入 `Payment` 后不能用数字建单请求号、预授权流水或支付令牌补齐成交流水。

## 如何区分重复请求、超时和退款冲突

SDK 的 [RefundStatus](../src/GlobalPay.Core/Models/PaymentEnumsAndActions.cs) 只有 `Pending`、`Succeeded` 和 `Failed`。**`Review`（待复核）由宿主保存。** 宿主也可以单独保存复核标记，关键是重启后所有写入路径都能识别它。

| 场景 | 如何判断 | 宿主应如何处理 |
| --- | --- | --- |
| 重复请求 | 同一商户、同一业务退款号已有预留 | 核对原付款和退款金额。相同则复用记录，必要时查退。不同则拒绝本次请求，不能覆盖原预留 |
| 渠道仍在处理 | SDK 返回 `Pending`，例如 ZaloPay 已受理或 MoMo 未查到匹配明细 | 未决退款继续占用额度。迟到的 `Pending` 不能覆盖已有终态 |
| 提交或查退超时 | 调用抛出异常，没有取得新结论 | 提交可能已出站时保留预留，按原编号对账。查退超时保留查询前的状态，不把已确认的记录改回 `Pending` |
| 渠道响应与预留冲突 | 金额、退款流水等与原记录不符，SDK 抛出 `PaymentProtocolException` | 保留原编号和占用，单独记录可归属的冲突信息，暂停自动入账、释放额度和补退 |
| 前后终态冲突 | 同一笔退款已记为 `Failed`，后来又收到 `Succeeded`，或反过来 | 宿主对照持久化历史，冻结该支付尝试的新退款，连同已发出的其他退款一起复核。单次 SDK 调用无法判断历史终态 |
| 确认终态且无冲突 | 原账户、原付款、退款标识和可核实的金额均匹配，且没有未解决的冲突 | 幂等记账。重新使用失败退款释放的额度前，先确认没有在途查退或复核标记 |

**渠道返回成功，为什么仍需复核？** [ZaloPay 回归测试](../tests/GlobalPay.UnitTests/ZaloPayRefundTests.cs)模拟了这样一笔退款。已保存的渠道退款流水为 `100`，预期退款金额为 50,000 VND。查退返回 `return_code=1`、流水 `101`，未给出金额。SDK 抛出协议异常。即使 `ObservedStatus` 为 `Succeeded`，也不能把原流水改成 `101` 或认定已退 50,000 VND。`ObservedAmount` 仍为 `null`。

## 统一读取退款冲突

提交或查退抛出 `PaymentProtocolException` 时，可像 [README 示例](../README.zh-CN.md#退款与跨日查询)那样检查 `error.InnerException is IRefundConflictEvidence evidence`。用本地保存的商户绑定、业务退款号和请求号定位记录，不用异常里的流水号反查归属。原有 `MomoRefundConflictException`、`ZaloPayRefundConflictException` 仍可按原类型处理。

| 只读字段 | 使用约束 |
| --- | --- |
| `ObservedStatus` | 冲突响应中的渠道状态。即使为 `Succeeded`，也不能据此认定退款成功 |
| `ObservedRefundId` | 可空。只供比对，不覆盖已保存的流水 |
| `ObservedAmount` | 可空。保留实际观测到的异常值，缺失时不从本地申请金额补齐 |
| `RawStatusCode`、`RawSubStatusCode` | 原始主码及可空子码。含义由渠道解释 |

**没有冲突明细也要处理异常。** 例如 [Airwallex](../tests/GlobalPay.UnitTests/AirwallexRefundQueryTests.cs) 在账户、原付款和返回的请求标识通过校验后，才会对流水或金额冲突提供观测值。账户不符、缺少金额或无法关联原请求时可能没有 `IRefundConflictEvidence`。此时保留原记录，通过可信的渠道记录核实归属。不要吞掉异常、自动释放额度或换号补退。

## 宿主怎样保留待复核记录

[ZaloPay SQLite 示例](../samples/Host/ZaloPayHost.cs)在提交和查退时处理带有冲突明细的协议异常。即使 SDK 正常返回，示例也会核对数据库中已有的终态、金额和流水。

1. 同一事务内向 `refund_reviews` 写入首次冲突，将 `refunds.state` 置为 `Review`，保留原流水。事务提交后才抛出 `InvalidOperationException`。
2. 同一支付尝试有待复核记录时，阻止新退款。并发请求、进程重启和后续查询都不能自动解除标记。如果查退超时，或收到不带冲突明细的协议异常，示例保留原状态并向上抛出异常。
3. 核对原退款和所有已发出的补退后，由宿主决定如何更正账务和解除限制。示例没有自动解冻入口。进程中断遗留的 `refund_checks` 按[迁移指南](../MIGRATION.md#复核中断的退款查询)逐笔核实。

[宿主回归测试](../tests/GlobalPay.UnitTests/HostLifecycleTests.cs)覆盖相反终态、查询超时、重启后的并发补退和首次冲突保留。

## 接入与测试

- 已有 `IPaymentGateway` 和 `IRefundablePaymentProvider` 无新增必实现成员。自定义装饰器按需转发 `IRefundPreparationGateway`。自定义渠道实现 `IRefundPreparationProvider`，本地验证后只返回请求号。未实现时新入口报 `UNSUPPORTED_OPERATION`。原 `PrepareZaloPayRefundAsync` 继续走已注册的渠道操作并复用校验逻辑。
- [网关回归](../tests/GlobalPay.UnitTests/RefundPreparationTests.cs)覆盖原绑定、撤销、取消、旧渠道和请求号不可替换。[多租户测试](../tests/GlobalPay.UnitTests/PaymentLookupConcurrencyTests.cs)覆盖相同键、配置轮换、并发取消和 HTTP 超时。
- [独立进程](../tests/GlobalPay.UnitTests/MerchantProcessTests.cs)模拟提交超时后由两个新进程读取同一预留。[共享测试场景](../tests/GlobalPay.AotSmokeTest/RefundRecoverySmoke.cs)也用于 .NET 6 包消费、裁剪与 Native AOT。
