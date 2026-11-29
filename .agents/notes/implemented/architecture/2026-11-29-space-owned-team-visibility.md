# Agent Note: 空间归属团队的可见性边界

Status: implemented

## Problem

自动创建的 `Space Owners (...)` 团队以 `Team.SpaceId = 0` 保存，真实空间归属记录在 `Space.OwnerTeamId`。如果把所有 `SpaceId = 0` 都视为系统共享团队，其他空间的调用方就能读到该 Owner 团队的成员和角色。创建过程又分多步保存，若中间状态可见，同样会泄露尚未完成归属的团队。

## Decision

团队可见性统一由 `TeamDataProvider` 计算：

- 指定空间时，`Team.SpaceId == spaceId` 的团队可见。
- `SpaceId = 0` 且未被任何 `Space.OwnerTeamId` 引用的团队作为共享系统团队可见。
- `SpaceId = 0` 且由其他空间关联的 Owner 团队不可见。
- `spaceId = null` 保留系统级读取语义。

`SpaceService.CreateAutoTeamAsync` 在单一数据库事务边界内写入团队、scoped role 和 `Space.OwnerTeamId`。没有现有事务时由该方法提交；已有 EF 事务时创建保存点并仅回滚本轮写入；已有 ambient transaction 时加入外层事务，由外层决定提交。失败路径回滚事务并清理本轮 tracked state。

列表、详情、成员和角色读取共用同一可见性谓词；不可见统一抛 `TeamNotFoundException`，映射为 HTTP 404。

## Alternatives considered

### 只按已保存的 `Space.OwnerTeamId` 过滤

实现简单，但无法关闭团队和 scoped role 已提交、归属尚未提交的创建窗口。双连接回归已证明该路径会泄露。

### 按团队名称前缀识别 Owner 团队

能挡住当前命名格式，但名称可被修改，也会把用户创建的普通团队误判为 Owner 团队；不能作为权限边界。

### Owner 团队直接写入真实 `SpaceId`

可在第一次保存时就隔离，但会改变现有 `SpaceId = 0` 内置团队语义，并扩大写权限路径的影响范围。

## Consequences

收益：

- 未完成归属的 Owner 团队对并发读取不可见。
- 已关联的 Owner 团队保持 `SpaceId = 0` 和 `Space.OwnerTeamId` 的既有数据模型。
- 自有事务、EF 保存点和 ambient transaction 都有明确提交/回滚路径。

代价：

- 已有 EF 事务必须支持保存点，否则自动 Owner 团队创建会失败。
- ambient transaction 内失败会终止整个外层事务；调用方此前在同一事务中的写入也会回滚。
- 空间记录本身、成员同步和内置 Feed 仍由现有流程分别保存，后续失败可能保留已创建的空间或已正确关联的团队。

## Verification

- `OwnerTeamSpaceServiceTests` 使用两个独立 `SquidDbContext` 和真实 data provider，覆盖提交前不可见、提交后关联、EF 保存点回滚和 tracker 清理。
- 定向单元测试：38/38 通过。
- 全量单元测试：12,912/12,912 通过。
- 定向集成测试：234/234 通过。
- `dotnet build Squid.sln --no-restore`：0 错误。
- PostgreSQL 16 ambient transaction 冒烟通过。
