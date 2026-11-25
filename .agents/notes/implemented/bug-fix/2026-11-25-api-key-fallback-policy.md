# Agent Note: API Key 通过全局回退授权策略

Status: implemented

## Problem

Squid 的 HTTP API 同时注册 JWT 与 `X-API-KEY` 两种认证方案。显式标注 `[Authorize]` 的控制器可以通过 API Key 访问；未标注 `[Authorize]`、依赖 ASP.NET Core 全局 `FallbackPolicy` 的业务控制器却只尝试默认 JWT 方案，携带有效 API Key 仍返回 `401`。

这会让同一套“用户 API Key 可调用业务 API”的承诺在不同控制器上表现不一致，并使项目、发布、任务、空间等大量业务接口无法用于自动化集成。

## Decision

`DefaultPolicy` 与 `FallbackPolicy` 都显式接受 JWT 与 API Key 两种认证方案：

- `DefaultPolicy`：`Jwt` + `ApiKey`
- `FallbackPolicy`：`Jwt` + `ApiKey`

认证成功只代表请求具有已解析的用户身份。业务权限仍由 Mediator 管道中的 `[RequiresPermission]` 和空间成员校验决定，API Key 不获得额外权限，也不会绕过业务授权。

## Alternatives considered

### Why not add `[Authorize]` to every controller?

这会重复表达全局回退策略已经承担的保护意图，并需要维护 20 多个控制器。若后续新增控制器忘记标注，API Key 行为会再次与现有控制器分叉。

### Why not make API Key the default authentication scheme?

JWT 仍是浏览器交互和现有 Bearer 客户端的主路径。改变默认方案会影响未携带凭证时的 challenge 行为，并扩大与本次缺陷无关的兼容风险。

### Why not remove the fallback policy?

回退策略是防止新增端点默认公开的安全边界。移除它会让遗漏 `[Authorize]` 的端点变成匿名可访问，属于安全回退。

## Consequences

收益：

- 所有受保护的控制器采用一致的 JWT/API Key 认证能力。
- API Key 仍继承所属用户的权限，不扩大授权范围。
- 未携带凭证的请求仍返回 `401`。

代价：

- `FallbackPolicy` 与 `DefaultPolicy` 的方案列表需要同步维护。两者目前都在同一扩展方法中声明，降低漂移风险。

## Verification

- 新增真实 HTTP 测试 `ApiKeyFallbackAuthorizationTests`，覆盖回退策略端点：
  - 有效 `X-API-KEY` 返回 `200`
  - 有效 JWT 返回 `200`
  - 无凭证返回 `401`
- 修复前 API Key 用例实际返回 `401`；修复后 3 个用例全部通过。
