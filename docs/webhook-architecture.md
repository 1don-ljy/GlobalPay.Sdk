# GlobalPay.Sdk · Webhook 订阅与多商户回调架构设计

**设计提案 · 2026-12-13 · 基线 2.0.0 / `0741cbc`**

配套文档包括[现有单网关设计](dynamic-multi-merchant.md)和[平台差异、兼容性与上线评审](webhook-compatibility-review.md)。下文区分 2.0 已有 API 与拟增加的能力。本次只交付设计和评审。

## 1. 先看调用方要做什么

假设商城 A 和商城 B 共用同一个 Airwallex 收款账户，商城 C 使用 MoMo。买家付款、关掉浏览器，三天后客服发起部分退款。系统必须能从渠道通知找回原订单，把结果送给正确的商城。即使商户刚换了密钥、订阅或默认店铺，订单归属也要保持不变。

**建议保留一个 `IPaymentGateway`。下单服务只选择收款商户，业务系统按原单分发结果。** 渠道通知地址由商户接入环节管理。管理后台负责订阅，回调服务负责验签和可靠接收。普通下单代码无需判断某个渠道是否有订阅 API。

| 角色 | 需要提供的内容 | 系统行为 |
| --- | --- | --- |
| 商户接入人员 | 租户、环境、收款账户、需要接收的事件 | 生成平台通知入口。MoMo、ZaloPay 保存默认地址，Airwallex 认领既有订阅或按需创建 |
| 下单服务 | 授权范围、订单、金额、支付尝试、业务接收方 | 走同一个选路、预留、提交过程。新订单沿用商户通知策略 |
| 回调服务 | 服务端路由标识、原始请求及请求头 | 确定验签配置，验证来源和账户，写入持久化收件箱，按渠道应答 |
| 订单与退款服务 | 已核实的通知、原交易记录 | 校验金额、币种、状态与归属，写出履约或退款任务，必要时查单 |
| 运维与商户后台 | 经授权的订阅变更、异常处理 | 处理配置差异、换代、补查和停用。应用重启不创建远程订阅 |

### 三个容易混淆的地址

| 地址或标识 | 谁使用 | 保存在哪里 |
| --- | --- | --- |
| `ReturnUrl` | 买家完成支付流程后返回页面 | 支付请求。页面展示结果时向自己的后端查单 |
| 渠道通知地址 | 支付平台将通知发送到我方受控入口 | 订单参数、应用默认设置或远程订阅，依据产品能力决定 |
| `DestinationId` | 我方将核实后的业务事件送到商城 A、B 或其他内部系统 | 宿主订单记录。由服务端授权，引用内部消费者或已审核目的地 |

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
    Admin["商户接入后台"] --> Plan["通知配置与订阅管理"]
    Plan -->|订单参数| Store["商户配置与端点映射"]
    Plan -->|有权限时管理订阅| Remote["支付平台"]
    Plan -->|保存订阅版本与密钥引用| Store
    Order["订单服务"] -->|选择并保存绑定| DB[("订单、退款与业务接收方")]
    Order --> Gateway["IPaymentGateway"]
    Gateway -->|按绑定取配置| Store
    Gateway -->|按渠道协议提交| Remote
    Remote -->|HTTP 通知| Ingress["统一接收入口"]
    Ingress -->|定位验证配置| Store
    Ingress --> Verify["渠道验签、解析与商户归属校验"]
    Verify --> Inbox[("持久化收件箱")]
    Inbox --> Worker["核对原单与状态"]
    Worker --> DB
    Worker -->|缺少可信结果时查单| Gateway
    Worker --> Outbox[("业务事件发件箱")]
    Outbox --> Dest["商城、财务、售后"]
```

- **交易路径**沿用 2.0 的 `PaymentScope → PaymentSelection → PaymentBinding`。解析器按版本加载商户。支付、查单、退款不会产生订阅管理请求。
- **管理路径**仅由获授权的后台任务触发。外部商户 Store 继续提供只读快照，配置写入、密钥存储、变更通知和审计由宿主负责。禁止在 DI 注册、`Build()`、缓存未命中或刷新令牌时创建订阅。
- **通知路径**先按受信任的服务端配置定位验证范围。能唯一定位商户时复用现有网关。多账户共享一份订阅时，先按订阅验签，再在授权账户集合内确定绑定。
- **可靠性边界**由宿主数据库提供。收件箱持久化后即可应答，不等发货或下游 HTTP 完成。现有小型宿主也可以在一个事务内完成去重、状态更新及发件箱写入。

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

首期只实现现有三个渠道需要的组合。能力可由渠道内的显式描述符提供，宿主策略只保存选择和约束。现有 `PaymentProviderDescriptor` 继续服务支付选路，避免把密钥、URL、订阅状态或管理权限塞入收银台候选。

## 3. 调用方示例

### 3.1 新订单 · 可用 2.0.0 编译

默认约定为每个商户预先配置受控入口。Airwallex 先确认订阅可用，MoMo 配 `DefaultIpnUrl`，ZaloPay 配 `DefaultCallbackUrl`。下单服务仍然只注入交易网关。下面的 `tryReserve` 是宿主的数据库操作，示例中的拒绝任意 `NotifyUrl` 属于该宿主策略。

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

        var choice = await gateway.ResolveBindingAsync(scope,
            new PaymentRouteCriteria { ProviderKey = key }, request, ct);

        if (choice.Binding.ChannelKey == PaymentProviders.ZaloPay)
        {
            var id = await gateway.GenerateZaloPayOrderIdAsync(
                choice.Binding, request.PaymentAttemptId, ct);
            choice = choice with { Request = choice.Request with { ProviderOrderId = id } };
        }

        if (!await tryReserve(choice, destinationId, ct))
            throw new InvalidOperationException("Reconcile the existing attempt.");

        return await gateway.CreatePaymentAsync(choice.Binding, choice.Request, ct);
    }
}
```

调用前先按租户和尝试号查重。授权 `destinationId`，按渠道规则预生成稳定请求号。`tryReserve` 在事务中保存完整绑定、选择版本、订单与渠道编号、有效产品、金额币种和接收方，只有首次预留已提交才返回真。并发冲突或提交超时后按原记录对账。示例中的 ZaloPay 分支仅负责预生成渠道编号。

确有按单选择外部通知入口的场景，宿主可以另存经授权的 `EndpointId`，从白名单生成地址并随尝试冻结。仅允许渠道支持、宿主明确放开且请求能保持同一绑定的组合。2.0 的动态 MoMo、ZaloPay 仍固定地址。建议优先用 `DestinationId` 在内部按订单分发，无需放宽这个限制。

### 3.2 统一 HTTP 接收 · 可用 2.0.0 编译

一个路由模板 `POST /payments/hooks/{endpointKey}` 服务所有独立商户。`resolveUnique` 从服务端的唯一索引恢复完整绑定，找不到或不唯一就终止。`persist` 只有在持久化完成或已确认是同一条重复通知时才成功返回。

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

HTTP 层保留原始字节，拒绝重复的关键签名头，使用端点配置确定渠道，应答规则见[评审中的渠道表](webhook-compatibility-review.md)。示例只覆盖一对一映射，省略 HTTP 应答和异常转换。`GetRegistrationAsync` 只返回可接新单的注册，用它重新选商户会拦下正在清算的历史订单。

### 3.3 订阅管理 · 拟议接口，尚未实现

授权后台可选用 `IWebhookSubscriptionManager`，独立提供管理凭据和审计权限。调用只传服务端已经批准的目标配置编号与修订号，避免传入任意 URL、密钥或其他租户的远程资源 ID。

```text
检查差异    manager.PlanAsync(subscriptionKey, desiredRevision, ct)
应用变更    manager.EnsureAsync(subscriptionKey, desiredRevision, ct)
认领存量    manager.AdoptAsync(subscriptionKey, verifiedRemoteId, ct)
申请退役    manager.RetireAsync(subscriptionKey, expectedRevision, ct)
```

`EnsureAsync` 返回本地操作编号、结果和远程资源引用。常见结果为已一致、已创建、已更新、需要换代、待核对或不支持。服务端按操作编号查询最终结果。渠道客户端在内部支持分页列举、读取、创建、更新及删除。对仅支持后台手工配置的产品，提供核对清单。只有订单回调的渠道直接校验本地地址，管理 API 明确返回不支持。

## 4. 多商户如何选择密钥

验签密钥的归属由渠道协议决定。[Airwallex 的密钥属于订阅](https://www.airwallex.com/docs/developer-tools/webhooks/webhooks-overview)，一个收款商户可以订阅多次，一份获授权的订阅也可能覆盖多个账户。[其投递文档](https://www.airwallex.com/docs/developer-tools/webhooks/listen-for-webhook-events)列出时间戳和签名头，事件 `id` 标识事件，账户字段可以为空。设计不能假设每条通知带有远程订阅 ID。

| 实际关系 | 如何选验签材料 | 如何确定订单商户 | 建议 |
| --- | --- | --- | --- |
| 多个独立商户，各一份订阅 | 共用同一路由模板，路径中各有一个随机 `EndpointKey` | 路径映射到原绑定，验签后复核账户与订单 | **首选，兼容 2.0** |
| 同一完整 URL，多个独立密钥 | 在服务端限定的入口组中，以未认证账户字段查唯一候选。查不到或多条即停止 | 验证原始报文，再核对签名覆盖的账户和候选绑定 | 仅在字段稳定、全组唯一时开放。账号缺失、同账号多密钥均须分开路径 |
| 一个订阅覆盖多个获授权账户 | 路径定位订阅及其密钥，先验签一次 | 用已验证账户在该订阅的授权映射中找唯一绑定，复核原单 | 需要新增独立的订阅验签能力 |
| 一个商户有多份订阅或正在换代 | 每份订阅版本一个可区分的入口和密钥引用 | 多个入口可映射至同一绑定，业务去重跨订阅版本 | 现有单个 `WebhookSecret` 无法同时覆盖 |

例如 A、B 的路径分别为 `/payments/hooks/{keyA}` 和 `/payments/hooks/{keyB}`。两者进同一个处理函数，路径值由服务器生成，建议使用至少 128 位随机值。`EndpointKey` 只用于检索，不能代表授权，也不能包含密钥。对外统一错误信息。验签失败禁止遍历其他商户密钥，禁止改用默认商户。

### 4.1 身份与验证顺序

1. **入口限制。** 固定部署域名、允许的渠道和环境。按来源和端点限流，限制报文大小，拒绝冲突的关键头、重复身份字段或不同别名给出不同账户的请求。服务端生成 HTTPS 回调地址，禁止直接采用浏览器提交的 URL 或未校验的 Host 头。
2. **选择验证配置。** 优先查端点索引。只有显式启用同 URL 兼容模式时，允许解析最少量未认证字段作为索引线索。此时不读取订单、不触发业务。若没有唯一候选，拒绝或隔离，禁止按全库订单号搜索。
3. **执行渠道协议。** 保留原始请求字节，按协议使用原文、规范字段或指定的字符串验签。需要时间窗口的协议在验证时检查投递时间。重投和业务事件的发生时间分别处理。只收到资源 ID 时，限制在已知绑定和本地订单映射内，通过已授权的渠道 API 查询，核实前只记录待查工作。
4. **确定处理主体。** 已验证的账户、商户号或应用 ID 必须符合服务器上的授权映射。仅在组织范围内有效的事件交给专属处理流程，不能绑定到任意订单。入站身份不可直接转换成出站代收授权。若多个租户共用实际收款账户，必须有全局唯一的渠道交易归属索引，无法区分就隔离。
5. **校验业务。** 在原绑定分区内核对渠道订单号、交易号、收款账户、币种、金额及原退款预留。允许通知先于建单响应到达，此时持久化为待关联，等待响应映射或主动对账。禁止根据当前默认路由重新选商户。

### 4.2 一份订阅覆盖多个账户时

建议在渠道包内部把「验证报文和读取已认证主体」与「映射到已授权的交易绑定」分开，给已有 `VerifyNotificationAsync(binding, raw)` 和新增接收流程复用。同一签名只验证一次。内部验证结果应携带渠道、环境判据、订阅版本、已验证的账户、事件 ID 和原始资源关联信息。不得向业务调用方开放可以自行构造的“已验签”凭证。

```mermaid
sequenceDiagram
    participant C as 渠道
    participant R as 回调服务
    participant V as 订阅验证器
    participant S as 授权映射与收件箱
    participant W as 订单处理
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

该图描述已通过验签的支付事件。无法验签、账户冲突、密钥撤销时停止业务处理。共享订阅需要从独立配置读取验证材料，禁止先借任意商户的 Provider 验签，再改写返回的绑定。跨租户共享默认关闭。确有平台授权时，在端点所属的平台范围下维护明确的账户白名单和环境映射。

## 5. 商户接入与订阅生命周期

### 5.1 数据如何落库

以下是宿主的逻辑数据模型，可复用现有商户、订单及消息表。固定商户可用只读配置保存端点映射。启用自动订阅管理或异步投递时，需要可恢复的持久化记录。

| 记录 | 关键字段与约束 |
| --- | --- |
| 通知策略 | 完整注册身份、操作类型、产品、配置版本、地址来源、允许的端点、是否要求通知就绪。支付与退款分别决策 |
| 接收端点 | 内部 `EndpointId`、唯一 `EndpointKey`、所属服务、渠道、允许环境、有效期、接收方式。一对一时关联不可变 `PaymentBinding`。旧路径永不转给其他商户 |
| 订阅及版本 | 稳定逻辑订阅 ID、所有者范围、外部账户或应用、环境、渠道、用途、代次、远程 ID、端点、事件集合、API 版本、验证材料引用、状态。每个逻辑订阅至多一个主版本，允许短期接收旧版本 |
| 订阅账户映射 | 订阅版本、认证后的外部主体、环境 → 唯一授权绑定。商户注册 ID 在租户和环境内唯一。多个订阅可指向同一绑定 |
| 管理操作 | 逻辑订阅、目标修订、动作、稳定请求号、目标摘要、执行租约与版本、远端结果。相同变更唯一，旧执行者不得覆盖新修订 |
| 订单和退款 | 原 `PaymentBinding`、尝试与渠道编号、业务接收方、有效通知策略版本、必要时保存实际订单回调地址。退款关联原支付 |
| 收件箱与发件箱 | 分别存渠道观察记录与业务动作。独立唯一键、处理状态、下次重试时间、受控审计字段。密钥只保存版本化引用 |

`PaymentBinding` 继续表达原交易的收款身份。订阅 ID、验签密钥版本和 HTTP 地址会变，留在通知配置中。如果新增独立验证缓存，应按订阅版本和密钥版本隔离并单独失效。使用 2.0 单密钥路径时，变更渠道配置后递增注册修订并向各节点发送 `IMerchantCacheInvalidator.Invalidate`。固定注册需协调重建。配置缓存不能代替持久化的订阅台账。

### 5.2 如何确保重启不会重复注册

[Airwallex 管理 API](https://www.airwallex.com/docs/api/webhooks/webhooks)要求使用具备相应权限的 Scoped API Key。创建要提供地址、事件集合、载荷版本与幂等请求号。现有更新接口只支持 URL。事件集合或版本变化需按替换流程处理。不同产品、账户结构及密钥权限先核实可用操作。

| 条件 | 建议处理 |
| --- | --- |
| 已有手工订阅 | 明确认领远程 ID，核对账户范围、环境、端点、版本、事件和验证材料。不能因同 URL 就认领或删除 |
| 首次创建 | 先预留可用路径，持久化操作与请求号，再在事务外调用渠道。成功后安全保存密钥引用、远程 ID 和核验结果，发布配置 |
| 已一致或应用重启 | 启动时只加载本地配置。重复执行 `EnsureAsync` 无写请求。主动巡检可读取远端状态 |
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

## 6. 可靠处理与对账

- **投递去重。** 有稳定事件 ID 时使用渠道、环境、已认证来源范围与事件 ID。Airwallex 换代时不能把订阅代次作为唯一分区。MoMo 组合原绑定、`orderId`、`requestId` 和结果码。ZaloPay 支付按原绑定及 `zp_trans_id` 核对。同一标识出现冲突内容时隔离审查。只有资源 ID 的信号允许重复刷新，不能永久按资源 ID 去重。
- **业务去重。** 独立约束同一订单的履约和同一退款预留的额度变更，防止回调、主动查询、双订阅和人工补偿造成重复执行。持久化收件箱后由工作进程处理，事务内校验当前状态，写业务变更、发件箱和完成标记。下游按业务动作 ID 幂等消费。
- **应答与失败。** 同一合法重复返回相同的成功应答。已验签但尚不支持的类型先可靠留档再按协议确认，不触发履约。验签失败、歧义、数据库暂不可用分别记录，不用一律 `200` 掩盖错误。重试耗尽或未知结果进入对账队列。支付成功后迟到的处理中事件不能回退成功状态。退款和争议保留各自的状态。
- **运维。** 监测订阅差异、验签失败、归属冲突、重复率、应答耗时、最老未处理时间和待查金额。按权限审计接管、换代和删除操作。对必须留存的原文加密并设保留期，日志不包含密钥、签名、完整报文或完整回调路径。定期按绑定补查缺失通知。
