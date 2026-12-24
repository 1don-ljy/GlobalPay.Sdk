# GlobalPay.Sdk · Webhook 订阅与多商户回调架构设计

**2.1 预览版 · 单绑定验签与显式订阅管理**

[多商户网关](dynamic-multi-merchant.md)负责原绑定解析和状态检查。[历史评审](webhook-compatibility-review.md)保留 2.0.0 基线 `0741cbc` 与订阅扩展 `a74e9cb` 的实测结果。本文第 3 节是接入示例，第 4.1 节是现行账户校验，第 4.2 节是尚未实现的多账户订阅方案。

## 1. SDK 的职责到哪里为止

**宿主提供 HTTP 入口，SDK 负责验证和解析。** 收到回调时沿用 `IPaymentGateway`，可以复用已有 Controller 或 Minimal API。SDK 不监听端口、注册路由或启动后台任务。验签本身没有数据库依赖。入站去重、状态更新和履约由宿主持久化。生产环境的 MoMo 手动确认另需[共享决策存储](../MIGRATION.md#升级-momo-手动确认)。

| 环节 | SDK 负责 | 调用方负责 |
| --- | --- | --- |
| 下单 | 选路、按绑定取配置、按渠道协议传递适用的通知参数 | 授权商户，提供受控地址，保存原单与 `PaymentBinding` |
| 收到通知 | 接收 `PaymentBinding` 与 `WebhookRawContext`，按配置验签、核对渠道身份并解析通知 | 提供 Controller 或其他入口，保留原始请求，从受信任配置确定唯一绑定 |
| 处理结果 | 区分支付、退款和暂不支持的通知，提供渠道应答格式说明 | 核对原单、去重、可靠保存，决定何时向渠道返回什么结果 |
| 管理订阅 | Airwallex 渠道包提供显式的远程 API 调用 | 决定是否以及何时调用，管理权限、密钥、订阅记录和故障恢复 |

已有回调接口的客户可以只调用 `gateway.VerifyNotificationAsync(binding, raw, ct)`。独立订阅决定支付平台把事件发往哪里。这个地址可以指向另一套服务，创建订阅的应用无需同时接收回调。

以下用商城 A 和 B 共用收款账户的场景说明接入方式。文中的端点标识、业务接收方和持久化流程都由调用方定义。

### 买家回跳地址、渠道通知地址与业务接收方

| 地址或标识 | 谁使用 | 保存在哪里 |
| --- | --- | --- |
| `ReturnUrl` | 买家完成支付流程后返回页面 | 支付请求。页面展示结果时向自己的后端查单 |
| 渠道通知地址 | 支付平台将通知发送到我方受控入口 | 订单参数、应用默认设置或远程订阅，依据产品能力决定 |
| `DestinationId`（调用方示例字段） | 调用方按原单把核实后的事件交给商城 A、B 或其他业务系统 | 可复用已有订单归属字段。单一业务系统可以省略 |

A、B 共用一个收款商户时，两笔订单可以使用同一订阅、同一入口、同一密钥。验签后按原 `PaymentBinding` 与渠道订单号找到各自的 `DestinationId`。付款和退款都沿用原归属。商城地址变更只更新内部投递配置。外部商户需要接收二次通知时，单独生成业务事件、签名和重试记录，禁止透传渠道密钥或原始报文。

### 同一套下单调用，平台实际收到什么

以下示例都省略 `NotifyUrl`。商城 A、B 由同一结算主体收款，商城 C、D 各有自己的收款商户。表中路径是示意值，实际使用完整的受控 HTTPS 地址。

| 订单 | 本地保存的收款绑定和业务接收方 | 向渠道发送的通知配置 | 收到通知后 |
| --- | --- | --- | --- |
| A-101 | `aw-01`、`shop-a` | 接入时已订阅路径 `/payments/hooks/key1`，建单不传异步地址 | 核对原单后只向 A 投递 |
| B-102 | `aw-01`、`shop-b` | 复用同一订阅，建单不管理订阅 | 同一密钥验签，按原单向 B 投递 |
| C-103 | `momo-02`、`shop-c` | 每次建单将配置地址写入 `ipnUrl`，路径为 `/payments/hooks/key2` | 核对原单后向 C 投递 |
| D-104 | `zalo-03`、`shop-d` | 每次建单将配置地址写入 `callback_url`，路径为 `/payments/hooks/key3` | 核对原单后向 D 投递 |

如果 B 改用独立收款账户，给新账户分配新的绑定和订阅入口。新订单使用新配置，B-102 的后续退款仍按原绑定处理。表中短名称代表完整的服务端绑定，不能直接拿短名称跨租户查单。

## 2. 整体调用关系

```mermaid
flowchart TB
    subgraph Host["调用方应用"]
        Order["下单与退款"]
        Endpoint["自有回调入口"]
        Lookup["按入口查找原绑定"]
        Process["核对订单、去重与可靠保存"]
        Admin["可选的订阅管理操作"]
    end
    subgraph SDK["GlobalPay.Sdk"]
        Gateway["IPaymentGateway 交易操作"]
        Verify["VerifyNotificationAsync"]
        Api["Airwallex 订阅 API（显式启用）"]
    end
    Platform["支付平台"]
    Order --> Gateway --> Platform
    Admin --> Api --> Platform
    Platform -->|HTTP 通知| Endpoint
    Endpoint --> Lookup
    Lookup -->|绑定与原始请求| Verify
    Verify -->|已验证的通知| Process
    Process -->|接收结果| Endpoint
    Endpoint -->|按渠道协议应答| Platform
```

- **交易路径**沿用 2.0 的 `PaymentScope → PaymentSelection → PaymentBinding`。解析器按版本加载商户。支付、查单、退款不会产生订阅管理请求。
- **管理路径**仅由获授权的调用方显式触发。外部商户 Store 继续提供只读快照。DI 注册、`Build()`、缓存刷新和令牌更新均不会操作远程订阅。
- **通知路径**由调用方定位唯一绑定。网关按原绑定验签，返回通知或抛出异常。多账户共享一份订阅的验签设计见第 4.2 节，2.1 预览版仍要求预先确定绑定。
- **应答时机**由调用方控制。验签成功只证明报文通过渠道校验。调用方需要确认已可靠接收或已处理同一事件，才返回成功应答。

### 能力如何组合

按**渠道、产品、操作和 API 版本**维护能力表，支付和退款分别配置。宿主再依据商户实际权限、合同和端点策略收窄范围。不要用单个 `Mode = Order / Subscription`，同一产品可能同时有默认地址和单笔覆盖，通知也可能只提供查询线索。

| 独立问题 | 可选答案 | 影响 |
| --- | --- | --- |
| 哪一步确定地址 | 请求传入、应用默认、远程订阅、仅查询 | 是否向支付或退款请求写入通知字段 |
| 同时配置如何处理 | 订单覆盖、各自独立、互斥、未确认 | 仅执行文档确认的规则。未知组合在配置阶段拒绝 |
| 谁管理订阅 | 无远程资源、后台手工、授权 API | 管理后台只显示可执行操作。没有管理权限不影响已配置的接收入口 |
| 从哪里接收 | HTTP、受信事件总线、定时查询 | 各自处理身份认证和确认机制 |
| 结果如何确认 | 验证事件、本地验签后解密、远程验签、认证查询 | 只有得到可信状态才进入业务处理 |
| 如何定位商户 | 固定绑定、订阅下已授权账户集合、受限候选索引 | 决定先定位商户还是先验证订阅 |

这张表用于评审不同协议，无需把每一行变成公共接口。渠道包只实现实际支持的协议。现有 `PaymentProviderDescriptor` 继续服务支付选路，调用方管理端点策略、接收方式和管理权限。

## 3. 调用方示例

### 3.1 新订单 · 2.1 预览版

默认约定为每个商户预先配置受控入口。Airwallex 先确认订阅可用，MoMo 配 `DefaultIpnUrl`，ZaloPay 配 `DefaultCallbackUrl`。下单服务仍然只注入交易网关。下面的 `tryReserve` 是宿主的数据库操作，该宿主统一使用预设入口。Airwallex 建单拒绝 `NotifyUrl`。外部 MoMo、ZaloPay 需要与注册一致的 HTTPS 通知地址。

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using GlobalPay;
using GlobalPay.Providers.ZaloPay;

public static class Checkout
{
    public static async Task<PaymentResult> PayNewAsync(
        IPaymentGateway gateway, PaymentScope scope, PaymentProviderKey key,
        CreatePaymentRequest request, string destinationId,
        Func<PaymentSelection, string, CancellationToken, Task<bool>> tryReserve,
        CancellationToken ct)
    {
        if (request.NotifyUrl != null || string.IsNullOrWhiteSpace(request.PaymentAttemptId))
            throw new ArgumentException("Use a configured endpoint and a stable attempt ID.");

        var choice = await gateway.ResolveBindingAsync(scope, key, request, ct);
        if (!await tryReserve(choice, destinationId, ct))
            throw new InvalidOperationException("Reconcile the existing attempt.");

        return await gateway.CreatePaymentAsync(choice, ct);
    }
}
```

调用前先按租户、环境和尝试号查重。授权 `destinationId`，按渠道规则提供稳定请求号。ZaloPay 的编号在选择时生成或校验。`tryReserve` 在事务中保存完整绑定、修订、准备后的请求、路由条件、原始指纹及接收方。仅首次成功提交预留后返回真。并发冲突或提交超时按原记录对账。保存渠道响应的 `Identifiers`，以便处理先于建单响应到达的通知。

如果固定注册允许逐单指定通知地址，宿主可保存经授权的 `EndpointId`，从白名单生成地址并随尝试冻结。Airwallex 建单不接受该字段。外部 MoMo、ZaloPay 注册只能使用预先配置的 HTTPS 地址，显式传入的值须与配置一致。多个业务系统共享收款商户时，可用 `DestinationId` 在内部投递。

### 3.2 调用方已有的回调入口 · 可用 2.0.0 编译

下面的 `Callback` 是调用方代码。可由现有 Controller 调用，也可用于其他宿主。示例选用 `POST /payments/hooks/{endpointKey}`，客户可以保留自己的地址。`resolveUnique` 从服务端的唯一索引恢复完整绑定，找不到或不唯一就终止。`persist` 只有在持久化完成或已确认是同一条重复通知时才成功返回。

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using GlobalPay;

public static class Callback
{
    public static async Task AcceptAsync(
        IPaymentGateway gateway, string endpointKey, WebhookRawContext raw,
        Func<string, CancellationToken, Task<PaymentBinding>> resolveUnique,
        Func<PaymentBinding, WebhookNotification, CancellationToken, Task> persist,
        CancellationToken ct)
    {
        var binding = await resolveUnique(endpointKey, ct);
        var notice = await gateway.VerifyNotificationAsync(binding, raw, ct);
        await persist(binding, notice, ct);
    }
}
```

HTTP 层按收到的字节构造 `WebhookRawContext.RawBody`，保留签名所需的请求头。避免先把 JSON 解析后重新编码。拒绝重复的关键签名头。示例省略 HTTP 应答和异常转换。`GetRegistrationAsync` 只返回活跃注册。`Draining` 期间仍可拿原端点保存的绑定验签，`Revoked` 后停止使用该密钥。

| 渠道 | 验证输入和业务条件 | 可靠接收后的成功应答 |
| --- | --- | --- |
| [Airwallex](../src/GlobalPay.Providers.Airwallex/AirwallexWebhooks.cs) | 时间戳与原始正文，另核对事件账户和对象归属。支付须核实足额实扣 | HTTP 200，退款和已留档的未知通知也由宿主应答 |
| [MoMo](../src/GlobalPay.Providers.Momo/MomoPaymentProvider.cs) | 按协议字段重建签名输入，核对 `partnerCode` 与原单。`9000` 仅代表授权，手动决策前必须按原绑定查单 | HTTP 204，空正文 |
| [ZaloPay](../src/GlobalPay.Providers.ZaloPay/ZaloPayPaymentProvider.cs) | 使用 Key2 校验原始 `data` 字符串，再按应用、订单、金额和交易号核对 | HTTP 200，JSON 正文中的 `return_code` 为 `1` |

`PaymentNotification.Payment` 提供 `RecommendedAckStatusCode` 和 `RecommendedAckBody`。SDK 不写入宿主响应。成功应答只确认可靠接收。业务终态和履约需单独判定。

### 3.3 Airwallex 订阅 API · 当前源码

[管理扩展](../src/GlobalPay.Providers.Airwallex/AirwallexWebhookOperations.cs)和[请求、结果模型](../src/GlobalPay.Providers.Airwallex/AirwallexWebhookContracts.cs)位于 Airwallex 包。仍通过 `IPaymentGateway` 调用，无需改变交易网关契约。MoMo 和 ZaloPay 继续使用订单通知参数。

1. 在**授权管理服务**的固定或外部商户配置中，设置 `AirwallexOptions.WebhookManagement = new AirwallexWebhookCredentials(clientId, apiKey, loginAsAccountId)`。为此使用独立的 [Scoped API Key](https://www.airwallex.com/docs/developer-tools/api/manage-api-keys)。付款和管理凭据各有自己的 Client ID、Key、缓存与刷新锁。普通收银台和回调服务不需要载入管理凭据。2.1 预览版中，独立管理和验签服务也可省略支付密钥。使用显式绑定保留身份，验签时还需期望账户和正时间容差。
2. 在管理服务的构建器上显式调用一次 `AddAirwallexWebhookManagement()`，见[可编译示例](../README.zh-CN.md)。需要同时注册 Airwallex 并提供有效的 `Active` 绑定。未启用操作时返回 `UNSUPPORTED_OPERATION`，绑定未配置管理凭据时返回 `WEBHOOK_MANAGEMENT_DISABLED`。已有订阅可以直接用原有的验签流程。
3. 检查操作者、目标账户、订阅 ID 和通知地址的授权。可选的 `loginAsAccountId` 只用于管理登录的 `x-login-as`。已绑定的代收账户沿用 `x-on-behalf-of`。两者与入站通知的 `WebhookAccountId` 分开。平台实际授权范围由管理密钥和渠道权限决定。不能仅凭绑定或同一个 URL 推断某条远程订阅属于本商户。 支付登录的 `AirwallexOptions.LoginAsAccountId` 单独保存在原绑定中。只有验签凭据的进程也必须恢复原登录身份，不能把公开端点 ID 填入账户字段。
4. 管理调用使用标准沙箱或生产环境，设置管理凭据时不接受 `CustomBaseUrl`。调用方负责配置版本发布、存储和故障恢复。应用启动、普通支付和验签均不会触发远程订阅的创建或修改。

| 操作 | 方法 | 关键约定 |
| --- | --- | --- |
| 创建 | `CreateAirwallexWebhookAsync` | 请求号最长 50 字符。提供 HTTPS 地址、真实日期格式的 API 版本和非空、不重复的事件集合。调用方提前保存请求号 |
| 读取 | `GetAirwallexWebhookAsync` | 传入已授权的远程订阅 ID，返回的 ID 必须一致 |
| 分页 | `ListAirwallexWebhooksAsync` | 一次仅读取一页。传回 `PageAfter` 或 `PageBefore` 作为 `page`，SDK 对书签进行 URL 编码 |
| 修改 | `UpdateAirwallexWebhookUrlAsync` | 仅发送 URL。不能在更新时修改事件集合或版本 |
| 删除 | `DeleteAirwallexWebhookAsync` | 核对返回 ID 后返回 `deleted` 原值。HTTP 200 仍可能为 `false` |

`AirwallexWebhook.GetSigningSecret()` 显式读取平台返回的可空验签密钥。管理调用不会替换现有 `WebhookSecret`。不要记录密钥、完整 URL、订阅载荷或令牌。调用方将密钥写入自己的安全存储后，再按第 5 节更新接收配置。

管理操作失败可从 `PaymentApiException` 查看 HTTP 状态和错误码，SDK 不向上返回原始错误报文。收到冲突、超时或与请求不一致的响应时，先核实远端状态。SDK 不自动重试写操作、不根据 URL 认领已有订阅、不执行定时巡检。

## 4. 多商户如何选择密钥

验签密钥的归属由渠道协议决定。[Airwallex 的密钥属于订阅](https://www.airwallex.com/docs/developer-tools/webhooks/webhooks-overview)，一个收款商户可以订阅多次，一份获授权的订阅也可能覆盖多个账户。[其投递文档](https://www.airwallex.com/docs/developer-tools/webhooks/listen-for-webhook-events)列出时间戳和签名头，事件 `id` 标识事件，账户字段可以为空。设计不能假设每条通知带有远程订阅 ID。

| 实际关系 | 如何选验签材料 | 如何确定订单商户 | 建议 |
| --- | --- | --- | --- |
| 多个独立商户，各一份订阅 | 共用同一路由模板，路径中各有一个随机 `EndpointKey` | 路径映射到原绑定，验签后复核账户与订单 | **首选，兼容 2.0** |
| 同一完整 URL，多个独立密钥 | 宿主如必须兼容，可在受限入口组内用未认证字段索引唯一候选 | 对候选绑定验签，再核对已签名的账户及订单 | SDK 不自动搜索。缺字段、匹配多条或验签失败即停止，优先拆分路径 |
| 一个订阅覆盖多个获授权账户 | 路径定位订阅及其密钥，先验签一次 | 用已验证账户在该订阅的授权映射中找唯一绑定，复核原单 | 需要新增独立的订阅验签能力 |
| 一个商户有多份订阅或正在换代 | 每份订阅版本一个可区分的入口和密钥引用 | 多个入口可映射至同一绑定，业务去重跨订阅版本 | 现有单个 `WebhookSecret` 无法同时覆盖 |

两个独立商户可以分别使用 `/payments/hooks/{key1}` 和 `/payments/hooks/{key2}`，由同一处理函数接收。调用方生成随机路径标识。`EndpointKey` 只用于检索，不能代表授权，也不能包含密钥。验签失败禁止遍历其他商户密钥，禁止改用默认商户。

### 4.1 身份与验证顺序

1. **入口限制。** 固定部署域名、允许的渠道和环境。按来源和端点限流，限制报文大小，拒绝冲突的关键头、重复身份字段或不同别名给出不同账户的请求。服务端生成 HTTPS 回调地址，禁止直接采用浏览器提交的 URL 或未校验的 Host 头。
2. **选择验证配置。** 优先查端点索引。只有宿主自行实现同 URL 的受限索引时，允许解析最少量未认证字段作为索引线索。此时不读取订单、不触发业务。若没有唯一候选，拒绝或隔离，禁止按全库订单号搜索。
3. **执行渠道协议。** 保留原始请求字节，按协议使用原文、规范字段或指定的字符串验签。需要时间窗口的协议在验证时检查投递时间。重投和业务事件的发生时间分别处理。只收到资源 ID 时，限制在已知绑定和本地订单映射内，通过已授权的渠道 API 查询，核实前只记录待查工作。
4. **确定处理主体。** 已验证的账户、商户号或应用 ID 必须符合服务器上的授权映射。仅在组织范围内有效的事件交给专属处理流程，不能绑定到任意订单。入站身份不可直接转换成出站代收授权。若多个租户共用实际收款账户，必须有全局唯一的渠道交易归属索引，无法区分就隔离。
5. **校验业务。** 在原绑定分区内核对渠道订单号、交易号、收款账户、币种、金额及原退款预留。允许通知先于建单响应到达，此时持久化为待关联，等待响应映射或主动对账。禁止根据当前默认路由重新选商户。

#### Airwallex 支付与退款账户核对

[事件定义](https://www.airwallex.com/docs/developer-tools/webhooks/listen-for-webhook-events)中的外层 `account_id` 表示事件所属账户。[SDK 通知模型](../src/GlobalPay.Providers.Airwallex/Models/AirwallexDtos.cs)同时兼容 `accountId`。SDK 先验证原始字节签名和投递时间，再按 `WebhookAccountId ?? OnBehalfOfAccountId` 核对外层账户。两个名称同时出现时必须一致。验签或外层账户校验失败会抛出 `WebhookSignatureException`。

[退款对象](https://www.airwallex.com/docs/api/payments/refunds/create)和[支付意图](https://www.airwallex.com/docs/api/payments/payment_intents/retrieve)中的 `connected_account_id` 表示关联账户。SDK 对创建、查询和通知里出现的该字段核对原代收账户，自营绑定拒绝意外代收。退款对象若另有 `account_id`，SDK 延续原查退逻辑，独立核对该字段。两个字段不能相互覆盖。

| 原绑定与事件 | 支付意图对象 | 退款对象 |
| --- | --- | --- |
| 自营，未指定代收账户 | 可省略账户字段。拒绝意外的 `connected_account_id` | 同样拒绝意外代收。若有 `account_id`，须匹配外层事件账户 |
| 代收账户等于事件账户 | 可省略。返回的 `connected_account_id` 须一致 | 可省略。返回的 `connected_account_id` 和 `account_id` 须各自一致 |
| 代收账户与事件账户不同 | 必须返回匹配的 `connected_account_id` | 至少有一个匹配的 `connected_account_id` 或 `account_id`。两者都返回时都须匹配 |

跨账户事件的额外归属检查由 [SDK](../src/GlobalPay.Providers.Airwallex/AirwallexPaymentProvider.cs)执行。已经通过外层验签但对象账户冲突或缺少所需证据时，抛出 `PaymentProtocolException`。暂停履约或额度变更，按原绑定查单或查退。通过原账户发出的创建和查询 API 调用允许响应省略代收字段。

已验签支付通知通过 `PaymentNotification.Payment.Metadata` 提供只读业务字段。先检查绑定和金额币种，再与原业务单核对。缺失时不要用本地建单请求补齐。默认 System.Text.Json 输出忽略这些字段，跨进程投递时显式选取所需内容。若缺少意图 ID，`FindPaymentAsync` 会按[商户单号补查](airwallex-recovery.md)，查单与回调共用原单入账事务和待办唯一键。

`PaymentNotification.Payment.SubscriptionAccountId` 和 `RefundNotification.AccountId` 保留外层事件账户。支付事件须核对原意图和订单金额，`SUCCEEDED` 但实扣不符或缺失时按 `Pending` 处理。退款核对原支付意图、退款号、币种和**该笔退款的预留金额**。部分退款不能直接与原支付总额比较。详见[支付和退款账户回归测试](../tests/GlobalPay.UnitTests/AirwallexWebhookTests.cs)。

已验签的退款通知也要与已保存的查退结果核对。若流水、金额或终态相互矛盾，保留原记录，按[退款冲突处理流程](refund-recovery.md#如何区分重复请求超时和退款冲突)复核。宿主应在同一事务中检查复核标记并更新账务，避免迟到的通知覆盖待复核记录。

### 4.2 多账户共享订阅的扩展边界（另行评审）

如果未来支持这种协议，渠道包可按指定订阅验证原始报文并返回已认证的账户、事件 ID 和资源信息。调用方再依据自身授权映射确定唯一交易绑定，复核环境与商户状态。现行的 `VerifyNotificationAsync(binding, raw)` 继续要求事先确定绑定。下图仅展示未来的职责分工。

```mermaid
sequenceDiagram
    participant C as 渠道
    participant R as 调用方入口
    participant V as SDK 订阅验证器（拟议）
    participant S as 调用方授权映射与收件箱
    participant W as 调用方订单处理
    C->>R: POST 原始通知
    R->>S: 通过端点查订阅和验签配置版本
    S-->>R: 密钥引用、允许的账户范围
    R->>V: 原文与可信验证配置
    V-->>R: 已验证的账户与事件
    R->>S: 匹配唯一绑定、复核状态、持久化去重
    alt 已提交或确认重复
        R-->>C: 按渠道规则应答
        W->>S: 领取待处理事件
        W->>W: 按原单核对，必要时查单
        W->>S: 事务写入状态、发件箱和处理结果
    else 临时故障
        R-->>C: 按渠道规则返回可重试结果
    end
```

该图描述已通过验签的支付事件。无法验签、账户冲突、密钥撤销时停止业务处理。共享订阅需要从独立配置读取验证材料，禁止先借任意商户的 Provider 验签，再改写返回的绑定。当前 SDK 未提供跨租户共享验签入口。确有平台授权时，在端点所属的平台范围下维护明确的账户白名单和环境映射。

## 5. 调用方接入参考 · 商户与订阅生命周期

### 5.1 可复用的业务数据

本节和第 6 节供有多商户运营需求的调用方参考。下表列出可选的业务记录。SDK 不新增业务表、建表脚本或订单仓储接口。单商户可直接使用固定绑定与已有订单记录。多商户可按需复用现有配置、订单及消息系统。

| 记录 | 关键字段与约束 |
| --- | --- |
| 通知策略 | 完整注册身份、操作类型、产品、配置版本、地址来源、允许的端点、是否要求通知就绪。支付与退款分别决策 |
| 接收端点 | 内部 `EndpointId`、唯一 `EndpointKey`、所属服务、渠道、允许环境、有效期、接收方式。一对一时关联不可变 `PaymentBinding`。旧路径永不转给其他商户 |
| 订阅及版本 | 稳定逻辑订阅 ID、所有者范围、外部账户或应用、环境、渠道、用途、代次、远程 ID、端点、事件集合、API 版本、验证材料引用、状态。每个逻辑订阅至多一个主版本，允许短期接收旧版本 |
| 订阅账户映射 | 订阅版本、认证后的外部主体、环境 → 唯一授权绑定。商户注册 ID 在租户和环境内唯一。多个订阅可指向同一绑定 |
| 管理操作 | 逻辑订阅、目标修订、动作、稳定请求号、目标摘要、执行租约与版本、远端结果。相同变更唯一，旧执行者不得覆盖新修订 |
| 订单和退款 | 原 `PaymentBinding`、尝试与渠道编号、业务接收方、有效通知策略版本、必要时保存实际订单回调地址。退款关联原支付 |
| 收件箱与发件箱 | 分别存渠道观察记录与业务动作。独立唯一键、处理状态、下次重试时间、受控审计字段。密钥只保存版本化引用 |

`PaymentBinding` 继续表达原交易的收款身份。订阅 ID、验签密钥版本和 HTTP 地址会变，留在通知配置中。如果新增独立验证缓存，应按订阅版本和密钥版本隔离并单独失效。使用现行单密钥路径时，变更渠道配置后递增注册修订并向各节点发送 `IMerchantCacheInvalidator.Invalidate`。固定注册需协调重建。配置缓存不能代替持久化的订阅台账。

### 5.2 如何确保重启不会重复注册

[Airwallex 管理 API](https://www.airwallex.com/docs/api/webhooks/webhooks)要求使用具备相应权限的 Scoped API Key。创建要提供地址、事件集合、载荷版本与幂等请求号。现有更新接口只支持 URL。事件集合或版本变化需按替换流程处理。不同产品、账户结构及密钥权限先核实可用操作。

| 条件 | 建议处理 |
| --- | --- |
| 已有手工订阅 | 明确认领远程 ID，核对账户范围、环境、端点、版本、事件和验证材料。不能因同 URL 就认领或删除 |
| 首次创建 | 先预留可用路径，持久化操作与请求号，再在事务外调用渠道。成功后安全保存密钥引用、远程 ID 和核验结果，发布配置 |
| 已一致或应用重启 | 无需重复注册。调用方如需核对状态，可显式读取远端订阅 |
| 只有地址变化 | 先启用新路径，确认可验签后更新远端 URL。旧路径保留到在途投递和重试处理完成 |
| 事件集合或版本变化 | 新一代使用独立路径，验证后切换，短时双收并跨代去重。排空后单独审批退役旧订阅。若渠道不允许重叠，安排暂停窗口和查单补偿 |
| 创建超时、系统崩溃、密钥保存失败 | 标记待核对，按同一请求号和外部归属分页查找。仅在渠道幂等约定允许时重放相同请求。多条、权限不足或无法恢复密钥时转人工，禁止生成新编号盲建 |
| 远程缺失或配置被人工修改 | 区分确实不存在、无权限、读取失败和人工停用。默认报告差异，只有策略明确授权时才重建自管资源 |

数据库唯一约束和条件更新控制多节点竞争。租约过期后接手者先查远端，使用原请求号。远程成功到本地生效之间可能已有通知，入口在就绪前按渠道返回临时失败或受控暂存原文，未验签不得入业务账。对重投能力不足的渠道主动查单。普通轮换仅允许同一订阅限定期限内的新旧验签材料，紧急撤销立即停止使用失效材料。

| 商户状态 | 新支付 | 已有交易和订阅 |
| --- | --- | --- |
| `Active` | 商户策略要求通知就绪时先检查就绪状态 | 正常处理。短时管理 API 故障不应阻塞已配置的接收路径 |
| `Draining` | 禁止 | 保留旧路径、历史绑定和退款核对，直到未决交易清理完成 |
| `Revoked` | 禁止 | 禁止使用撤销凭据处理交易或验签。共享订阅隔离该账户，其余账户独立处理。远端清理使用单独授权 |

## 6. 调用方接入参考 · 可靠处理与对账

- **投递去重。** 有稳定事件 ID 时使用渠道、环境、已认证来源范围与事件 ID。Airwallex 换代时不能把订阅代次作为唯一分区。MoMo 组合原绑定、`orderId`、`requestId` 和结果码。ZaloPay 支付按原绑定及 `zp_trans_id` 核对。同一标识出现冲突内容时隔离审查。只有资源 ID 的信号允许重复刷新，不能永久按资源 ID 去重。
- **业务去重。** 独立约束同一订单的履约和同一退款预留的额度变更，防止回调、主动查询、双订阅和人工补偿造成重复执行。持久化收件箱后由工作进程处理，事务内校验当前状态，写业务变更、发件箱和完成标记。下游按业务动作 ID 幂等消费。
- **应答与失败。** 同一合法重复返回相同的成功应答。已验签但尚不支持的类型先可靠留档再按协议确认，不触发履约。验签失败、歧义、数据库暂不可用分别记录，不用一律 `200` 掩盖错误。重试耗尽或未知结果进入对账队列。支付成功后迟到的处理中事件不能回退成功状态。退款和争议保留各自的状态。
- **运维。** 监测订阅差异、验签失败、归属冲突、重复率、应答耗时、最老未处理时间和待查金额。按权限审计接管、换代和删除操作。对必须留存的原文加密并设保留期，日志不包含密钥、签名、完整报文或完整回调路径。定期按绑定补查缺失通知。
