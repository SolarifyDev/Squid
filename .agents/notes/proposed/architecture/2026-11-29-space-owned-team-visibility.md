# Agent Note: 空间归属团队的可见性边界

Status: proposed

## Problem

自动创建的 `Space Owners (...)` 团队以 `Team.SpaceId = 0` 保存，真实空间归属记录在 `Space.OwnerTeamId`。现有团队读取若把所有 `SpaceId = 0` 都视为系统共享团队，会把其他空间 Owner 团队的成员和角色暴露给调用方。跨空间资源必须统一表现为不存在，不能泄露团队名称、成员或角色。

创建空间时，团队、scoped role 和 `Space.OwnerTeamId` 分步保存。即使读取逻辑识别了已保存的关联，在关联保存前仍存在一个可观察窗口；该窗口必须纳入隔离设计，不能只覆盖关联完成后的数据。

## Proposal

团队可见性统一由 `TeamDataProvider` 按以下规则计算：

- 指定空间时，`Team.SpaceId == spaceId` 的团队可见。
- `SpaceId = 0` 且未被任何 `Space.OwnerTeamId` 引用的团队作为共享系统团队可见。
- `SpaceId = 0` 且由其他空间关联的 Owner 团队不可见。
- `spaceId = null` 保留系统级读取语义。

Owner 团队的创建、scoped role 写入和 `Space.OwnerTeamId` 关联必须在同一数据库事务中提交，或者先写入可唯一标识待归属空间的持久状态，再允许团队被读取。提交前任何并发读取都不得把半成品当作共享系统团队。

列表、详情、成员和角色读取必须共用同一可见性谓词；不可见统一抛 `TeamNotFoundException`，映射为 HTTP 404。

## Alternatives considered

### 只按 `Space.OwnerTeamId` 过滤，不处理创建窗口

实现简单，并覆盖关联已保存后的查询；但复核已证明团队和 scoped role 可以先落库，在关联保存前被其他空间读取，因此不满足跨空间隔离契约。

### 按团队名称前缀识别 Owner 团队

能挡住当前命名格式，但名称可被修改，也会把用户创建的普通团队误判为 Owner 团队；不能作为权限边界。

### 给 Owner 团队直接写入真实 `SpaceId`

语义更直接，但会改变现有数据模型和读取方对 `SpaceId = 0` 内置团队的依赖，超出本次兼容范围。

## Acceptance criteria

- 两个真实空间的数据集中，各自列表只返回本空间团队、本空间 Owner 团队和真正共享的系统团队。
- 空间 A 无法读取空间 B Owner 团队的详情、成员或角色，统一得到 404。
- 在 Owner 团队写入与 `Space.OwnerTeamId` 关联之间并发发起读取，也不会暴露该团队。
- 系统级 `spaceId = null` 读取保持既有行为。
- 回归测试覆盖关联完成前、关联完成后的两种状态。

## Risks

- 将创建流程改为单事务需要确认现有 data provider 的保存边界，可能影响空间创建失败时的回滚行为。
- 如果采用“待归属状态”而不是事务，需要增加状态字段及迁移，并明确遗留数据回填。
- 本提案尚未实现；当前分支仍保留创建窗口风险，不能据此宣称跨空间隔离已完全解决。
