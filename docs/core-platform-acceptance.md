# 第二阶段核心平台验收

2026-12-14 在 `cc7216f` 基础上增加 4 个 SQL 集成用例。后端 API 和 SQL Server 范围通过，未更改业务代码或数据库结构。

## 验收证据

| 验收项 | 实测结果 | 证据 |
| --- | --- | --- |
| 独立数据库 | 本机 `PermissionSystem_IntegrationTests` 的 47 条迁移与源码一致。测试结束后，EA009、EA023 临时租户数均为 0 | `scripts/test-local-sqlserver.ps1` 与测试后只读核查 |
| SQL 回归 | 基线 52 个用例全部通过，增加 4 个后再次全过，无跳过 | `Category=SqlServer` |
| 多租户隔离 | 两个普通用户分别携带另一租户的请求头，角色列表和总数均只包含自身数据。跨租户角色修改和审批均返回 404，原角色权限保留 | `RoleList_OnlyReturnsSignedInTenantWhenHeaderNamesAnotherTenant` 及下两项接口用例 |
| 权限动态生效 | 通过角色权限分配接口撤权。旧凭据访问当前用户接口返回 401 和授权过期标记，刷新后权限消失，再次执行原操作返回 403 | `RoleAssignment_RevokesAccessImmediatelyAndRefreshEnforcesNewPermissions` |
| 工作流并发 | 20 路同意、同意与拒绝竞争、并发发起和状态流转四组场景各有 1 次提交成功、19 次冲突。另以两个不同幂等键并发调用审批接口，分别返回 200 和 409 | `EA017SqlServerConcurrencyTests` 和审批接口用例 |
| 消息一致性及异常恢复 | 业务回滚无残留消息，消息写入冲突回滚业务数据。模拟一次发布异常，检查重试次数、到期前不重发、到期后沿用原消息标识发布，以及已发布消息不再重发 | `EA023SqlServerTransactionalOutboxTests` |
| 登录、授权与审批 | 通过 OpenIddict 登录，匿名审批返回 401。对预置待审 Demo 单进行授权审批，核验任务、实例、单据、操作人、审批与完成记录、唯一状态流转和站内通知收件人 | `Approval_EnforcesTenantAndCommitsOrderHistoryAndNotificationOnce` |

新增的 HTTP 用例在 [OAuth 平台验收测试](../backend/PermissionSystem.IntegrationTests/Authentication/OAuthSqlServerIntegrationTests.Platform.cs)。消息恢复用例在 [Outbox 测试](../backend/PermissionSystem.IntegrationTests/Messaging/EA023SqlServerTransactionalOutboxTests.cs)。

## 复跑与计数

按[测试指南](testing-guide.md)准备本机独立库及依赖，在仓库根目录依次运行。使用独立构建配置避免复用占用中的编译输出。

```powershell
pwsh -NoProfile -File .\scripts\test-local-sqlserver.ps1 -Configuration CoreVerify2
pwsh -NoProfile -File .\scripts\test-local-sqlserver.ps1 -Configuration CoreVerify2 -AllIntegrationTests
dotnet test .\backend\PermissionSystem.UnitTests --no-restore -c CoreUnitVerify
dotnet test .\backend\PermissionSystem.Tests --no-restore -c CoreUnitVerify
```

单元测试 1,145 个、基础测试 45 个、集成测试 175 个，共 1,365 个通过，失败和跳过均为 0。SQL 专项 56 个已计入集成测试。

## 边界

- 通过 ASP.NET Core 测试宿主调用实际 HTTP 管道，数据库为本机 SQL Server。审批从预置的待审任务开始，未覆盖浏览器创建、提交及审批全流程。
- 审批通知使用 Direct 模式。Outbox 测试使用真实发布任务和 SQL 事务，测试总线模拟发送失败和成功，通过调整本条测试消息的重试时间验证到期分支。未连接外部 RabbitMQ，未验证代理重启、网络分区和跨进程消费。
- 这些结果仅适用于本次核心平台验收范围。部署、外部 SSO、Redis、多实例压力和灾备演练仍需在对应环境验证。
