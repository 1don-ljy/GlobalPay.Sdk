# 从公开 API 看三渠道能统一到哪一步

**支付补查已统一。** 建单响应丢失时，调用方只需从服务端原记录还原绑定和查询条件，调用 `gateway.FindPaymentAsync(binding, query, ct)`。常规查单保留 `QueryPaymentAsync`。三个渠道现已支持[统一退款准备和冲突信息](refund-recovery.md)。

![上个预览版有两条补查路径，当前网关按原绑定委托三个渠道分别查询](payment-lookup.svg)

## 能力发现、退款与支付补查的兼容性

本次能力发现与 `20c5a12` 对比，每个目标新增 4 个公开类型、8 个普通方法声明、1 个构造函数、5 个属性和 16 个枚举值，已有声明全部保留。普通方法包含三个位置的 `GetCapabilitiesAsync` 声明，分别用于可选接口、内置实现和扩展入口。应用只需调用一个[网关入口](../README.zh-CN.md#查询商户可用的渠道能力)。

此前的退款改造从 `38f7096` 到 `20c5a12` 增加了 4 个类型、4 个方法声明和 5 个只读属性。下面的入口移除仅涉及更早的支付补查改造。

- 支付补查的比较点为本分支早期预览版 `e643d77` 与移除入口后的 `c8c5db6`。之前已有统一补查，Airwallex 还可以走单独注册的操作。现在保留同一套[意图查询与商户单号搜索](../src/GlobalPay.Providers.Airwallex/AirwallexPaymentLookup.cs)，由[统一网关](../src/GlobalPay.Core/Gateway/PaymentLookup.cs)复核结果、写回原绑定。
- 三个目标各减少同一个公开扩展。ApiCompat 对 Airwallex 的每个目标各报告一条 `CP0002`。引用过旧方法的程序集需要[改调用并重新编译](../MIGRATION.md#接入三渠道统一补查)。仓库的 2.0 基线 `5ad9591` 没有该方法。通过 2.0 兼容检查不能说明任意两个预览版能直接替换 DLL。
- 仍用 `IPaymentGateway` 作为业务入口。静态扩展将调用转给可选的 `IPaymentLookupGateway`，后者解析原绑定，调用渠道的 `IPaymentLookupProvider`。原网关和渠道接口没有新增必实现方法。只代理 `ExecuteAsync` 的装饰器需要转发新能力，否则报 `UNSUPPORTED_OPERATION`。

| 同一场景 | 常规查单 `QueryPaymentAsync` | 中断恢复 `FindPaymentAsync` |
| --- | --- | --- |
| Airwallex 已有意图 ID | 按 ID 读取 | 同样按 ID 读取。即使超时或返回 404，也不再搜索其他意图 |
| Airwallex 缺少意图 ID | 拒绝缺失 ID | 按原账户和商户单号搜索。仅完整空页返回 `null`。多条或有下一页时报歧义 |
| MoMo 已保存原 `orderId` | 按原编号查，保留渠道错误 | 沿用原查询和授权凭据校验。错误码 42 有多种含义，不能转成 `null` |
| ZaloPay 原 `app_trans_id` 返回 2 / -101 | 沿用 `Pending` | 仅在没有处理中、非零金额或流水等冲突证据时返回 `null`，有冲突报协议错误 |

两种调用都需要原商户授权。补查不重新路由。超时、空结果、成功和等待确认必须分别处理，保留原预留。具体输入约束见[接入示例](../README.zh-CN.md#建单中断后统一补查)。

## 五个包的公开声明

从 NuGet 内的 DLL 读取声明，按所属类型与签名统计。三个目标 `net462`、`netstandard2.0`、`net8.0` 的清单一致，下表只计一份。普通方法包含接口声明、实现、显式编写的重写和每个重载。编译器生成的记录成员、属性访问器和构造函数不计入普通方法。扩展方法属于普通方法的子集。

| 包 | 公开类型 | 普通方法 | 其中扩展方法 | 其中直接扩展 IPaymentGateway |
| --- | ---: | ---: | ---: | ---: |
| Core | 90 | 132 | 5 | 5 |
| Extensions.DependencyInjection | 2 | 10 | 1 | 0 |
| Providers.Airwallex | 11 | 30 | 11 | 6 |
| Providers.Momo | 10 | 24 | 5 | 1 |
| Providers.ZaloPay | 6 | 27 | 8 | 4 |
| 合计 | 119 | 223 | 30 | 16 |

同一份清单另有 63 个公开构造函数、376 个属性、69 个字段和枚举值、8 个运算符和转换。支付补查改造将普通方法从 212 个减为 211 个，退款改造后为 215 个，能力发现接入后为 223 个。[IPaymentGateway](../src/GlobalPay.Core/Abstractions/IPaymentGateway.cs) 自身的 13 个方法保持不变。每个渠道各有 4 个注册重载，另有 DI 的 `AddGlobalPay` 和 Airwallex 的订阅管理注册。

## 哪些操作有重叠

| 相似入口 | 实际差异和建议 |
| --- | --- |
| [选择与建单](../src/GlobalPay.Core/Merchants/PaymentPreparation.cs)的两组重载 | 按商户键选定会检查预留指纹，按条件路由可自动选商户。传 `PaymentSelection` 建单会先检查选定的绑定、指纹和路由，再委托原方法。新接入优先使用选定结果，保留两组重载 |
| [ZaloPay 订单号](../src/GlobalPay.Providers.ZaloPay/ZaloPayMethods.cs) | `ResolveBindingAsync` 已准备 `ProviderOrderId`，正常建单不用再调用 `GenerateZaloPayOrderIdAsync`。后者适合只需要提前取号的流程。`GenerateOrderId` 使用实例时钟并校验，静态 `FormatAppTransId` 只负责格式化，不能代替校验 |
| [ZaloPay 退款](../src/GlobalPay.Providers.ZaloPay/ZaloPayConfiguration.cs) | 新流程优先 `PrepareRefundAsync`。兼容入口 `PrepareZaloPayRefundAsync` 复用同一取号与校验逻辑，一次解析原商户，补齐或复用退款号并校验。只取号用 `GenerateZaloPayRefundRequestIdAsync`，只检查已预留请求用 `ValidateZaloPayRefundAsync`。后者缺少预留号会拒绝。提交仍会重新校验 |
| [支付方式](../src/GlobalPay.Core/Gateway/ScopedPaymentMethods.cs) | `GetAvailablePaymentMethodsAsync` 查单个绑定。`GetAllAvailablePaymentMethodsAsync` 逐个读取，出错即停止。`GetPaymentMethodsReportAsync` 限制批量并发，分别返回成功和商户级错误。两种聚合已复用同一实现，保留不同失败语义 |
| [通知](../src/GlobalPay.Core/Gateway/PaymentGateway.cs) | 业务调用 `VerifyNotificationAsync`。只支持支付的渠道通过 `VerifyAndParseWebhookAsync` 返回已验签事件，由网关包装。Airwallex 可以区分支付、退款和不支持的事件。`CanHandleWebhook` 只用于初筛 |
| [注册和配置](../src/GlobalPay.Core/Gateway/PaymentGatewayBuilder.cs) | 每个渠道的配置委托包装 Options 重载。传绑定可指定状态和版本，无参注册面向外部配置。独立构建器与 [DI](../src/GlobalPay.Extensions.DependencyInjection/GlobalPayServiceCollectionExtensions.cs) 共享注册契约。保留这些静态扩展，业务代码无需分两套 |
| [请求与结果标识](../src/GlobalPay.Core/Models/TransactionIdentifiers.cs) | 旧顶层 `ProviderTransactionId` 在建单时可能是意图 ID、请求号或令牌。新代码保存类型化订单号、请求号和已确认的成交流水。授权凭据仅在内存中使用，重启后按原绑定重新查单获取。历史字段留给旧调用方 |
| [金额](../src/GlobalPay.Core/Primitives/Money.cs)、HTTP 和签名工具 | 币种快捷方法复用构造函数。`FromMajorExact` 会拒绝多余小数位，`FromMajor` 会按币种舍入。JSON、表单、原始字节与文本签名有不同输入约束，继续共用底层传输和计算实现 |

## 退款抽象的落地情况

| 能力 | 上一版 | 当前版 | 保留的差异 |
| --- | --- | --- | --- |
| 退款冲突信息 | 分别读取 [MoMo 异常](../src/GlobalPay.Providers.Momo/MomoRefundConflictException.cs)和 [ZaloPay 异常](../src/GlobalPay.Providers.ZaloPay/ZaloPayRefundConflictException.cs) | 两个原异常实现 `IRefundConflictEvidence`。Airwallex 在确认归属后也能提供冲突信息。宿主可统一检查 `PaymentProtocolException.InnerException` | 保留具体异常和原始状态码。观察到的状态、退款号、金额只供核对 |
| 退款准备 | 宿主单独处理 ZaloPay 编号。Airwallex 和 MoMo 在提交时选择请求号 | [PrepareRefundAsync](../src/GlobalPay.Core/Gateway/RefundPreparation.cs) 返回补齐原绑定和请求号的 `RefundRequest`，由[宿主](../samples/Host/ZaloPayHost.cs)持久化后调用已有 `RefundAsync` | Airwallex 需要意图 ID，MoMo 需要已确认的 transId，ZaloPay 需要 zp_trans_id 和含越南日期、应用号的退款号 |

## 渠道能力发现已接入

[GetCapabilitiesAsync](../src/GlobalPay.Core/Gateway/PaymentCapabilities.cs) 根据原绑定的配置版本、商户状态和当前网关已注册的操作计算可用能力。三个渠道共用 `PaymentCapability` 标志。宿主可直接检查 `Supports(PaymentCapability.QueryRefund)`，无需根据渠道名维护退款查询名单。详见[各渠道和状态对照表](dynamic-multi-merchant.md#按原绑定发现渠道能力)。

`GetAvailablePaymentMethodsAsync` 回答顾客当前能用什么方式支付。能力发现回答服务端能对这个商户执行哪些操作。它不加载凭据，也不验证远端授权或具体交易条件。扩展网关时需分别转发借助可选接口提供的补查、退款准备和能力发现。

**暂时留在渠道包。** 当前 11 个直接面向网关的渠道扩展中，Airwallex 有一项[银行查询](../src/GlobalPay.Providers.Airwallex/AirwallexConfiguration.cs)和五项[订阅管理操作](../src/GlobalPay.Providers.Airwallex/AirwallexWebhookOperations.cs)，MoMo 有[授权确认或取消](../src/GlobalPay.Providers.Momo/MomoConfirmation.cs)，ZaloPay 有上述四个编号与退款操作。订阅管理有独立凭据，授权决策需要真实授权凭据和持久化互斥。没有第二个具备相同语义的实现前，保留这些操作的类型和权限边界。低层 `SendAuthenticatedAsync` 不应通过业务网关暴露。

## 复核方式

在 Windows 上用 PowerShell 7.2 或更高版本运行[包验证](../eng/Verify-Packages.ps1)。脚本会在本轮工作目录中写入 `public-api.csv`，并检查每个目标上接收原绑定、`QueryPaymentRequest` 和取消令牌、返回支付结果的网关扩展只保留 Core 的 `FindPaymentAsync`。也可以用[清单工具](../eng/Get-PublicApi.ps1)检查同一版本的五个包。

```powershell
$feed = "artifacts/review-$([guid]::NewGuid().ToString('N'))"
./eng/Verify-Packages.ps1 -OutputDirectory $feed
$api = ./eng/Get-PublicApi.ps1 -Package (Get-ChildItem "$feed/*.nupkg").FullName
$api | Where-Object Framework -eq 'net8.0' | Group-Object Package,Kind
$api | Where-Object { $_.Framework -eq 'net8.0' -and $_.Extension } | Select-Object Package,Id,Returns
```

清单按文档 ID 列出声明，并附方法返回类型。它适合查找重叠入口。签名兼容性另由 ApiCompat 和已编译消费程序检查，语义差异由[统一补查](../tests/GlobalPay.UnitTests/PaymentLookupTests.cs)、[账户隔离](../tests/GlobalPay.UnitTests/AirwallexLoginAccountTests.cs)、[Airwallex 恢复](../tests/GlobalPay.UnitTests/AirwallexLookupTests.cs)、[并发](../tests/GlobalPay.UnitTests/PaymentLookupConcurrencyTests.cs)、[多进程重启](../tests/GlobalPay.UnitTests/MerchantProcessTests.cs)、[MoMo 退款](../tests/GlobalPay.UnitTests/MomoRefundQueryTests.cs)及 [ZaloPay 退款](../tests/GlobalPay.UnitTests/ZaloPayRefundTests.cs)覆盖。
