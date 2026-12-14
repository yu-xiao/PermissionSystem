using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PermissionSystem.Application.Roles;
using PermissionSystem.Domain.Entities;
using PermissionSystem.Domain.Enums;
using PermissionSystem.Infrastructure.Data;
using PermissionSystem.Shared.Results;

namespace PermissionSystem.IntegrationTests.Authentication;

public sealed partial class OAuthSqlServerIntegrationTests
{
    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task RoleList_OnlyReturnsSignedInTenantWhenHeaderNamesAnotherTenant()
    {
        using var factory = CreateFactory(Environment.GetEnvironmentVariable(ConnectionEnvName)!);
        using var client = factory.CreateClient();
        var first = TestIdentity.Create() with { PermissionCode = "system:role:view" };
        var second = TestIdentity.Create() with { PermissionCode = first.PermissionCode };
        try
        {
            await CreateIdentityAsync(factory, first);
            await CreateIdentityAsync(factory, second);
            await AssertOwnRoleAsync(first, second.TenantId);
            await AssertOwnRoleAsync(second, first.TenantId);
        }
        finally
        {
            await CleanupIdentityAsync(factory, first);
            await CleanupIdentityAsync(factory, second);
        }

        async Task AssertOwnRoleAsync(TestIdentity actor, Guid otherTenantId)
        {
            var login = await RequestPasswordTokenAsync(client, actor.UserName, actor.Password, actor.TenantId);
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/roles");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);
            request.Headers.Add("X-Tenant-Id", otherTenantId.ToString());
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var result = await response.Content.ReadFromJsonAsync<ApiResult<PagedResult<RoleResponse>>>();
            Assert.NotNull(result?.Data);
            Assert.Equal(1, result.Data.TotalCount);
            var role = Assert.Single(result.Data.Items);
            Assert.Equal(actor.TenantId, role.TenantId);
            Assert.Equal(actor.RoleId, role.Id);
        }
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task RoleAssignment_RevokesAccessImmediatelyAndRefreshEnforcesNewPermissions()
    {
        using var factory = CreateFactory(Environment.GetEnvironmentVariable(ConnectionEnvName)!);
        using var client = factory.CreateClient();
        var actor = TestIdentity.Create() with { PermissionCode = "system:role:update" };
        var other = TestIdentity.Create() with { PermissionCode = "system:role:update" };
        try
        {
            await CreateIdentityAsync(factory, actor);
            await CreateIdentityAsync(factory, other);
            var login = await RequestPasswordTokenAsync(client, actor.UserName, actor.Password, actor.TenantId);
            var target = $"/api/roles/{actor.RoleId}/permissions";
            var body = new { permissionIds = Array.Empty<Guid>() };
            using var foreign = await SendActionAsync(client, $"/api/roles/{other.RoleId}/permissions",
                body, login.AccessToken, other.TenantId);
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
            using var change = await SendActionAsync(client, target, body, login.AccessToken);
            Assert.Equal(HttpStatusCode.OK, change.StatusCode);
            using var stale = await SendCurrentUserAsync(client, login.AccessToken);
            Assert.Equal(HttpStatusCode.Unauthorized, stale.StatusCode);
            Assert.Equal("true", Assert.Single(stale.Headers.GetValues("X-Authorization-Stale")));
            var refreshed = await RequestRefreshTokenAsync(client, login.RefreshToken!);
            var user = await RequestCurrentUserAsync(client, refreshed.AccessToken);
            Assert.DoesNotContain(actor.PermissionCode, user.PermissionCodes);
            using var denied = await SendActionAsync(client, target, body, refreshed.AccessToken);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            using var scope = factory.Services.CreateScope();
            SetTenant(scope.ServiceProvider, other.TenantId);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.True(await db.RolePermissions.AnyAsync(x => x.RoleId == other.RoleId && x.PermissionId == other.PermissionId));
        }
        finally
        {
            await CleanupIdentityAsync(factory, actor);
            await CleanupIdentityAsync(factory, other);
        }
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task Approval_EnforcesTenantAndCommitsOrderHistoryAndNotificationOnce()
    {
        using var factory = CreateFactory(Environment.GetEnvironmentVariable(ConnectionEnvName)!);
        using var client = factory.CreateClient();
        var actor = TestIdentity.Create() with { PermissionCode = "workflow:task:approve" };
        var other = TestIdentity.Create() with { PermissionCode = actor.PermissionCode };
        var taskId = Guid.NewGuid();
        var path = $"/api/workflow/tasks/{taskId}/approve";
        var body = new { comment = "Approved in platform acceptance" };
        try
        {
            await CreateIdentityAsync(factory, actor);
            await CreateIdentityAsync(factory, other);
            await SeedApprovalAsync(factory, actor, taskId);
            using var anonymous = await SendActionAsync(client, path, body, null);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            var outsider = await RequestPasswordTokenAsync(client, other.UserName, other.Password, other.TenantId);
            using var foreign = await SendActionAsync(client, path, body, outsider.AccessToken, actor.TenantId);
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);

            var login = await RequestPasswordTokenAsync(client, actor.UserName, actor.Password, actor.TenantId);
            async Task<HttpStatusCode> ApproveAsync(string comment)
            {
                using var response = await SendActionAsync(client, path, new { comment }, login.AccessToken);
                return response.StatusCode;
            }

            var decisions = await Task.WhenAll(ApproveAsync("First decision"), ApproveAsync("Second decision"));
            Assert.Contains(HttpStatusCode.OK, decisions);
            Assert.Contains(HttpStatusCode.Conflict, decisions);

            using var scope = factory.Services.CreateScope();
            SetTenant(scope.ServiceProvider, actor.TenantId);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var task = await db.WorkflowTasks.SingleAsync(x => x.Id == taskId);
            Assert.Equal(WorkflowTaskStatus.Approved, task.Status);
            var instance = await db.WorkflowInstances.SingleAsync(x => x.Id == task.InstanceId);
            Assert.Equal(WorkflowInstanceStatus.Approved, instance.Status);
            var order = await db.DemoApprovalOrders.SingleAsync(x => x.WorkflowInstanceId == instance.Id);
            Assert.Equal(ApprovalStatus.Approved, order.ApprovalStatus);
            Assert.NotNull(order.ApprovedAt);
            var actions = await db.WorkflowRecords.Where(x => x.InstanceId == instance.Id).Select(x => x.Action).ToListAsync();
            Assert.Equal(2, actions.Count);
            Assert.Contains(WorkflowActionType.Approve, actions);
            Assert.Contains(WorkflowActionType.Complete, actions);
            var transition = await db.StateTransitionLogs.SingleAsync(x => x.BusinessId == instance.BusinessId);
            Assert.Equal("Pending", transition.FromState);
            Assert.Equal("Approved", transition.ToState);
            Assert.Equal(actor.UserId, transition.OperatorUserId);
            var notification = await db.Notifications.SingleAsync(x => x.LinkUrl == $"/workflow/instances/{instance.Id}");
            Assert.True(await db.UserNotifications.AnyAsync(x => x.NotificationId == notification.Id && x.UserId == actor.UserId));
        }
        finally
        {
            await CleanupApprovalAsync(factory, actor.TenantId);
            await CleanupIdentityAsync(factory, actor);
            await CleanupIdentityAsync(factory, other);
        }
    }

    private static async Task<HttpResponseMessage> SendActionAsync(HttpClient client, string path, object body,
        string? accessToken, Guid? tenantId = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Add("X-Idempotency-Key", Guid.NewGuid().ToString("N"));
        if (accessToken is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (tenantId.HasValue)
            request.Headers.Add("X-Tenant-Id", tenantId.Value.ToString());
        return await client.SendAsync(request);
    }

    private static async Task SeedApprovalAsync(WebApplicationFactory<Program> factory, TestIdentity actor, Guid taskId)
    {
        using var scope = factory.Services.CreateScope();
        var tenantId = actor.TenantId;
        SetTenant(scope.ServiceProvider, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var machineId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        const string businessType = "DemoApprovalOrder";
        db.StateMachineDefinitions.Add(new() { Id = machineId, TenantId = tenantId, BusinessType = businessType, Name = businessType });
        db.StateTransitions.Add(new()
        {
            TenantId = tenantId, MachineId = machineId, FromState = "Pending", ToState = "Approved",
            ActionCode = "Approve", ActionName = "Approve", RequiredPermission = actor.PermissionCode
        });
        db.WorkflowDefinitions.Add(new()
        {
            Id = definitionId, TenantId = tenantId, Code = businessType, Name = businessType,
            IsPublished = true, Status = WorkflowDefinitionStatus.Published
        });
        db.WorkflowNodes.AddRange(
            new WorkflowNode { TenantId = tenantId, DefinitionId = definitionId, NodeKey = "review", NodeName = "Review", NodeType = WorkflowNodeType.Approver },
            new WorkflowNode { TenantId = tenantId, DefinitionId = definitionId, NodeKey = "end", NodeName = "End", NodeType = WorkflowNodeType.End });
        db.WorkflowEdges.Add(new() { TenantId = tenantId, DefinitionId = definitionId, FromNodeKey = "review", ToNodeKey = "end" });
        db.WorkflowInstances.Add(new()
        {
            Id = instanceId, TenantId = tenantId, DefinitionId = definitionId, DefinitionCode = businessType,
            DefinitionName = businessType, BusinessType = businessType, BusinessId = orderId.ToString(), BusinessTitle = "Acceptance",
            StarterUserId = actor.UserId, StarterUserName = actor.UserName, CurrentNodeKey = "review",
            Status = WorkflowInstanceStatus.Running, StartedAt = DateTimeOffset.UtcNow
        });
        db.DemoApprovalOrders.Add(new()
        {
            Id = orderId, TenantId = tenantId, Title = "Acceptance", OrderNo = orderId.ToString("N"), Amount = 1,
            ApplicantUserId = actor.UserId, ApplicantUserName = actor.UserName, WorkflowInstanceId = instanceId,
            ApprovalStatus = ApprovalStatus.Pending
        });
        db.WorkflowTasks.Add(new()
        {
            Id = taskId, TenantId = tenantId, InstanceId = instanceId, NodeKey = "review", NodeName = "Review",
            ApproverUserId = actor.UserId, ApproverUserName = actor.UserName,
            Status = WorkflowTaskStatus.Pending, AssignedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
    }

    private static async Task CleanupApprovalAsync(WebApplicationFactory<Program> factory, Guid tenantId)
    {
        using var scope = factory.Services.CreateScope();
        SetTenant(scope.ServiceProvider, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.UserNotifications.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Notifications.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.StateTransitionLogs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.DemoApprovalOrders.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.WorkflowRecords.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.WorkflowTasks.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.WorkflowInstances.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.WorkflowEdges.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.WorkflowNodes.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.WorkflowDefinitions.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.StateTransitions.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.StateMachineDefinitions.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
    }
}
