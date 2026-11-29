# Agent Note: Owner 团队创建窗口的原子化修复

Status: implemented

## Problem

最终 review 判定自动 Owner 团队隔离仍有创建窗口：团队和 scoped role 先提交，`Space.OwnerTeamId` 后提交。第二个数据库连接在中间窗口内会把该团队当作共享系统团队读取。

## Decision

`SpaceService.CreateAutoTeamAsync` 的事务边界覆盖团队、scoped role 和 `Space.OwnerTeamId` 三项写入。没有现有事务时提交自有事务；已有 EF 事务时使用保存点；已有 ambient transaction 时复用外层事务。失败时回滚并把 `OwnerTeamId` 恢复为 `null`，清理本轮 tracked state。

回归测试使用两个真实数据库连接，在团队首次保存后暂停写入，验证第二连接看不到未提交团队；恢复后验证团队、角色和 Owner 关联一起可见。

## Alternatives considered

### 只修改团队名称或权限判断

无法覆盖任意命名的 Owner 团队，也不能阻止并发窗口内的读取。

### 直接给 Owner 团队写入真实 SpaceId

会改变现有数据模型语义和内置团队写权限，超出本次修复范围。

### 只依赖单元 mock 验证事务调用

无法证明数据库隔离行为；因此改为真实 EF repository、data provider 和双连接回归。

## Consequences

收益：

- 未提交的 Owner 团队不再对其他空间可见。
- 失败路径不会留下半成品团队、角色或 Owner 关联。
- 既有 EF 事务通过保存点保留外层事务状态。

代价：

- ambient transaction 内失败会中止整个外部事务。
- 提供程序必须支持保存点，才可在已有 EF 事务中执行该修复。

## Verification

`OwnerTeamSpaceServiceTests` 覆盖双连接隔离、提交后关联和失败回滚；定向单元测试 38/38、全量单元测试 12,912/12,912、定向集成测试 234/234 通过，解决方案构建 0 错误，PostgreSQL 16 ambient transaction 冒烟通过。
