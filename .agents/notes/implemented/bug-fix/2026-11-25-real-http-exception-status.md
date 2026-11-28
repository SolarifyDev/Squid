# Agent Note: API 异常返回真实 HTTP 状态

Status: implemented

## Problem

`GlobalExceptionFilter` 把所有已映射异常都包装成 `OkObjectResult`，导致权限、资源不存在、状态冲突和服务端错误在传输层统一表现为 HTTP 200。调用方即使读取 body 中的 `code`，也无法依赖标准 HTTP 语义处理错误；未适配的 HTTP 客户端会把失败误判为成功。

## Decision

`GlobalExceptionFilter` 使用 `ObjectResult`，其 `StatusCode` 与 `SquidResponse.Code` 都取同一份异常映射结果。响应 envelope、日志、`missingPermission`、`suggestedRoles` 和 `errorKind` 保持不变。

任务和团队新增可由过滤器识别的领域异常：

- `ServerTaskNotFoundException` → 404
- `ServerTaskStateTransitionException` → 409
- `ServerTaskAwaitingInterruptionException` → 409
- `ServerTaskForceCancelNotReadyException` → 409
- `TeamNotFoundException` → 404
- `TeamRuleConflictException` → 409
- `CrossSpaceAccessDeniedException` → 403

未映射的 `InvalidOperationException` 继续返回 500。`ServerTaskForceCancelNotReadyException` 是 force-cancel grace period 的专用类型，不能通过把通用 `InvalidOperationException` 映射为 409 来替代。

## Alternatives considered

### 为什么继续返回 HTTP 200？

这能保留旧调用方对成功状态码的假设，但会继续隐藏真实错误分类，迫使所有调用方解析 body `code`，与本次契约目标冲突。

### 为什么把所有 `InvalidOperationException` 映射为 409？

该类型同时用于配置错误、缺失数据和内部状态故障。全局映射会把服务端缺陷伪装成客户端冲突；因此只映射已经明确表达领域语义的异常类型，其余保持 500。

## Consequences

收益：

- 权限、不存在、冲突和服务端错误分别使用 403、404、409、500 等真实状态码。
- body `code` 与新 HTTP 状态一致，已读取 envelope 的调用方仍能获得完整信息。
- 领域异常名称和构造参数为后续任务提供稳定接口。

代价：

- 依赖 HTTP 200 判断成功的旧客户端需要改为处理非 2xx 响应；这是本次有意接受的契约修正。

## Verification

`GlobalExceptionFilterTests` 对每个映射同时断言 `ObjectResult.StatusCode`、`SquidResponse.Code` 及两者一致；既有 Octopus 导入错误和 `errorKind` 用例继续通过，权限 enrichment 的生产逻辑保持不变。定向测试命令：

```sh
dotnet test tests/Squid.UnitTests/Squid.UnitTests.csproj --filter FullyQualifiedName~GlobalExceptionFilterTests
```
