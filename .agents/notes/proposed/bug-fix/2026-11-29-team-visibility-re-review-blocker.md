# Agent Note: Owner 团队创建窗口阻塞 API 契约收尾

Status: proposed

## Problem

API Key/RESTful 契约优化的最终 scoped re-review 判定自动 Owner 团队隔离仍未完全解决：团队和 scoped role 先保存，`Space.OwnerTeamId` 后保存，中间窗口内其他空间仍可把该团队当作共享系统团队读取。现有回归只验证关联已经写入后的数据，未覆盖这个时间窗口。

因此 Task 6-10 可以作为检查点提交，但分支不能合并，也不能宣称最终 review clean。

## Proposal

在单独授权的修复轮中，按 [空间归属团队的可见性边界](../architecture/2026-11-29-space-owned-team-visibility.md) 处理 Owner 团队创建与读取的原子性，并增加关联完成前的并发回归。修复后重新执行最终 scoped re-review，通过后再进入分支整合。

## Alternatives considered

### 直接在本次提交前继续修复

可缩短暴露窗口，但会违反本 session 已确认的“最终 fix wave 只做一次 scoped re-review、不启动第二轮 fix wave”的收尾边界，也会把未复核的修复混入检查点提交。

### 忽略窗口并合并

现有隔离在常规请求下大多成立，但权限边界存在可触发的时间窗口，违反“跨空间统一 404、不泄露存在性”的硬约束。

## Acceptance criteria

- 创建流程在团队可被其他空间读取前完成归属关联，或通过事务保证不可见中间态。
- 新增并发回归测试覆盖归属写入前的读取。
- 最终 scoped re-review 明确判定 Critical 已解决。
- 分支在修复和复核完成前保持未合并状态。

## Risks

- 创建流程原子化可能涉及数据访问边界调整，需要评估现有事务和失败回滚。
- 如果先只做名称过滤或缓存，问题会在名称变更、并发或重启后重现。
