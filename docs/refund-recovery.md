# 退款准备、提交与重启恢复

三渠道共用 [PrepareRefundAsync](../src/GlobalPay.Core/Gateway/RefundPreparation.cs)、`RefundAsync` 和 `QueryRefundAsync`。业务服务从已授权的原支付记录恢复 `PaymentBinding` 和 `PaymentIdentifiers`，按商户及业务退款号查找已有预留。已有预留直接核对原请求。完整调用见[中文示例](../README.zh-CN.md#退款与跨日查询)。

```mermaid
flowchart TD
    lookup["按原绑定和业务退款号查预留"] -->|新退款| prepare["PrepareRefundAsync · 本地校验和取号"]
    prepare --> reserve{"原子占用余额并保存编号"}
    reserve -->|首次提交事务成功| submit["RefundAsync · 重新核对原商户"]
    reserve -->|唯一键冲突| saved["读取已保存的预留"]
    lookup -->|已有记录| saved
    submit -->|受理、超时或取消| saved
    saved -->|需要对账| read["QueryRefundAsync 或已验签通知"]
    submit -->|响应矛盾| review["保留预留，暂停自动处理"]
    read -->|响应矛盾| review
    submit -->|明确终态| finish["按原预留幂等更新账务"]
    read -->|明确终态| finish
    read -->|仍不确定| wait["保留占用，安排下一次对账"]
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

## 统一读取退款冲突

当提交或查询抛出 `PaymentProtocolException` 时，检查 `error.InnerException is IRefundConflictEvidence evidence`。旧的 `MomoRefundConflictException`、`ZaloPayRefundConflictException` 仍可按原类型处理。Airwallex 在账户和原单校验后，对退款编号或金额冲突提供相同的只读接口。

| 只读字段 | 使用约束 |
| --- | --- |
| `ObservedStatus` | 冲突响应中的渠道状态。即使为 `Succeeded`，也不能据此认定退款成功 |
| `ObservedRefundId` | 可空。只供比对，不覆盖已保存的流水 |
| `ObservedAmount` | 可空。保留实际观测到的异常值，缺失时不从本地申请金额补齐 |
| `RawStatusCode`、`RawSubStatusCode` | 原始主码及可空子码。含义由渠道解释 |

协议错误可能没有可归属的观测值。Airwallex 账户不符、缺少金额或无法关联原请求时不会提供该接口。传输超时和主动取消也不能当作退款失败。无论是否有观测值，均按原预留查证，避免自动释放余额或更换业务退款号。

[SQLite 宿主示例](../samples/Host/ZaloPayHost.cs)对提交与查退复用冲突处理，在同一事务中写入首次冲突并将原退款标记为 `Review`。重启后的并发请求不能覆盖原流水或绕过该标记。

## 接入与测试

- 已有 `IPaymentGateway` 和 `IRefundablePaymentProvider` 无新增必实现成员。自定义装饰器按需转发 `IRefundPreparationGateway`。自定义渠道实现 `IRefundPreparationProvider`，本地验证后只返回请求号。未实现时新入口报 `UNSUPPORTED_OPERATION`。原 `PrepareZaloPayRefundAsync` 继续走已注册的渠道操作并复用校验逻辑。
- [网关回归](../tests/GlobalPay.UnitTests/RefundPreparationTests.cs)覆盖原绑定、撤销、取消、旧渠道和请求号不可替换。[多租户测试](../tests/GlobalPay.UnitTests/PaymentLookupConcurrencyTests.cs)覆盖相同键、配置轮换、并发取消和 HTTP 超时。
- [独立进程](../tests/GlobalPay.UnitTests/MerchantProcessTests.cs)模拟提交超时后由两个新进程读取同一预留。[共享测试场景](../tests/GlobalPay.AotSmokeTest/RefundRecoverySmoke.cs)也用于 .NET 6 包消费、裁剪与 Native AOT。[宿主测试](../tests/GlobalPay.UnitTests/HostLifecycleTests.cs)验证数据库占用、冲突冻结与并发替代退款。
