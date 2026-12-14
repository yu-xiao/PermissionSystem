using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.EntityFrameworkCore;
using PermissionSystem.Application.Abstractions;
using PermissionSystem.Application.Messaging;
using PermissionSystem.Application.Tenants;
using PermissionSystem.Domain.Entities;
using PermissionSystem.Domain.Enums;
using PermissionSystem.Domain.Repositories;
using PermissionSystem.Infrastructure.Data;
using PermissionSystem.Infrastructure.Locks;
using PermissionSystem.Infrastructure.Options;
using PermissionSystem.Infrastructure.Queries;
using PermissionSystem.Infrastructure.Repositories;
using PermissionSystem.Infrastructure.Tenancy;
using PermissionSystem.Infrastructure.UnitOfWork;
using PermissionSystem.Shared.Constants;
using PermissionSystem.Shared.Exceptions;

namespace PermissionSystem.IntegrationTests.Messaging;

public sealed class EA023SqlServerTransactionalOutboxTests
{
    private const string ConnectionEnvName = "PERMISSION_SYSTEM_SQLSERVER_TEST_CONNECTION";

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task RolledBackBusinessTransaction_ShouldNotPersistOutboxMessage()
    {
        var tenantId = Guid.NewGuid();
        var userName = $"ea023-{Guid.NewGuid():N}";
        var messageId = Guid.NewGuid().ToString("N");

        await using (var setup = CreateContext(tenantId))
        {
            await setup.Database.MigrateAsync();
            setup.Tenants.Add(CreateTenant(tenantId));
            await setup.SaveChangesAsync();
        }

        try
        {
            await using var context = CreateContext(tenantId);
            var unitOfWork = new UnitOfWork(context);
            var userRepository = new Repository<User>(context);
            var outbox = CreateOutboxService(context, tenantId);

            await Assert.ThrowsAsync<InvalidOperationException>(() => unitOfWork.ExecuteInTransactionAsync(async token =>
            {
                await userRepository.AddAsync(CreateUser(tenantId, userName), token);
                await EnqueueAsync(outbox, messageId, tenantId, token);
                await unitOfWork.SaveChangesAsync(token);
                throw new InvalidOperationException("Simulate business transaction rollback.");
            }));

            await using var verification = CreateContext(tenantId);
            Assert.False(await verification.Users.IgnoreQueryFilters()
                .AnyAsync(entity => entity.TenantId == tenantId && entity.UserName == userName));
            Assert.False(await verification.OutboxMessages.IgnoreQueryFilters()
                .AnyAsync(entity => entity.TenantId == tenantId && entity.MessageId == messageId));
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task OutboxWriteFailure_ShouldRollBackBusinessWrite()
    {
        var tenantId = Guid.NewGuid();
        var userName = $"ea023-{Guid.NewGuid():N}";
        var messageId = Guid.NewGuid().ToString("N");

        await using (var setup = CreateContext(tenantId))
        {
            await setup.Database.MigrateAsync();
            setup.Tenants.Add(CreateTenant(tenantId));
            setup.OutboxMessages.Add(new OutboxMessage
            {
                TenantId = tenantId,
                MessageId = messageId,
                Exchange = "notifications",
                RoutingKey = "notification.created",
                MessageType = "NotificationCreated",
                Payload = "{}",
                Status = "Pending"
            });
            await setup.SaveChangesAsync();
        }

        try
        {
            await using var context = CreateContext(tenantId);
            var unitOfWork = new UnitOfWork(context);
            var userRepository = new Repository<User>(context);
            var outbox = CreateOutboxService(context, tenantId);

            var exception = await Assert.ThrowsAsync<BusinessException>(() => unitOfWork.ExecuteInTransactionAsync(async token =>
            {
                await userRepository.AddAsync(CreateUser(tenantId, userName), token);
                await EnqueueAsync(outbox, messageId, tenantId, token);
                await unitOfWork.SaveChangesAsync(token);
            }));

            Assert.Equal(ErrorCode.Conflict, exception.ErrorCode);

            await using var verification = CreateContext(tenantId);
            Assert.False(await verification.Users.IgnoreQueryFilters()
                .AnyAsync(entity => entity.TenantId == tenantId && entity.UserName == userName));
            Assert.Equal(1, await verification.OutboxMessages.IgnoreQueryFilters()
                .CountAsync(entity => entity.TenantId == tenantId && entity.MessageId == messageId));
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task PublisherFailure_RetriesWhenDueAndDoesNotRepublishCompletedMessage()
    {
        var tenantId = Guid.NewGuid();
        var messageId = Guid.NewGuid().ToString("N");
        var tenant = new TenantContext();
        tenant.SetTenant(tenantId, "Outbox recovery test");
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(Environment.GetEnvironmentVariable(ConnectionEnvName)!).Options;
        await using var db = new AppDbContext(options, tenant, new NullAuditContext());
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(CreateTenant(tenantId));
        await EnqueueAsync(CreateOutboxService(db, tenantId), messageId, tenantId, default);
        await db.SaveChangesAsync();
        var bus = new RecoveringMessageBus();
        var job = new OutboxPublisherJob(
            new TestOutboxRepository(db, tenantId), new Repository<JobExecutionLog>(db), new EfCoreAsyncQueryExecutor(),
            bus, new MemoryDistributedLock(new LockOptions()), new TraceContextAccessor(), new UnitOfWork(db),
            NullLogger<OutboxPublisherJob>.Instance, new SystemTenantScope(tenant, NullLogger<SystemTenantScope>.Instance),
            new TenantStatusChecker(db));

        async Task<OutboxMessage> RunPublisherAsync()
        {
            db.ChangeTracker.Clear();
            await job.ExecuteAsync();
            return await db.OutboxMessages.AsNoTracking().SingleAsync(x => x.MessageId == messageId);
        }

        var failed = await RunPublisherAsync();
        Assert.Equal(ReliableMessageStatus.Pending, failed.Status);
        Assert.Equal(1, failed.RetryCount);
        Assert.NotNull(failed.ErrorMessage);
        Assert.True(failed.NextRetryAt > DateTimeOffset.UtcNow);
        await RunPublisherAsync();
        Assert.Single(bus.Attempts);

        await db.OutboxMessages.Where(x => x.MessageId == messageId)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.NextRetryAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
        var recovered = await RunPublisherAsync();
        Assert.Equal(ReliableMessageStatus.Published, recovered.Status);
        Assert.NotNull(recovered.ProcessedAt);
        Assert.Null(recovered.ErrorMessage);
        Assert.Null(recovered.NextRetryAt);
        await RunPublisherAsync();
        Assert.Equal(2, bus.Attempts.Count);
        Assert.All(bus.Attempts, attempt => Assert.Equal((tenantId, messageId), attempt));
        await transaction.RollbackAsync();
    }

    // The publisher opens a system scope. Keep its batch limited to the tenant created by this test.
    private sealed class TestOutboxRepository(AppDbContext db, Guid tenantId)
        : Repository<OutboxMessage>(db), IRepository<OutboxMessage>
    {
        IQueryable<OutboxMessage> IRepository<OutboxMessage>.Query() => base.Query().Where(x => x.TenantId == tenantId);
    }

    private sealed class RecoveringMessageBus : IMessageBus
    {
        public bool IsEnabled => true;
        public bool IsOutboxPublisherEnabled => true;
        public List<(Guid? TenantId, string? MessageId)> Attempts { get; } = [];

        public Task PublishRawAsync(string exchange, string routingKey, string payload, string? messageType = null,
            string? headers = null, string? messageId = null, Guid? tenantId = null, CancellationToken cancellationToken = default)
        {
            Attempts.Add((tenantId, messageId));
            return Attempts.Count == 1
                ? Task.FromException(new IOException("Simulated broker interruption"))
                : Task.CompletedTask;
        }

        public Task PublishAsync<T>(T message, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task PublishAsync<T>(string routingKey, T message, string? exchangeName = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task PublishAsync(string exchange, string routingKey, object message,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SubscribeAsync<T>(string queueName, string routingKey, Func<T, CancellationToken, Task> handler,
            string? exchangeName = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task PublishToQueueAsync<T>(string queueName, T message,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static OutboxService CreateOutboxService(AppDbContext context, Guid tenantId)
    {
        return new OutboxService(
            new Repository<OutboxMessage>(context),
            new TestCurrentUserService(tenantId),
            new TraceContextAccessor { TraceId = "ea-023" },
            new EfCoreAsyncQueryExecutor());
    }

    private static Task<string> EnqueueAsync(
        IOutboxService outbox,
        string messageId,
        Guid tenantId,
        CancellationToken cancellationToken)
    {
        return outbox.EnqueueAsync(new CreateOutboxMessageRequest
        {
            TenantId = tenantId,
            MessageId = messageId,
            Exchange = "notifications",
            RoutingKey = "notification.created",
            MessageType = "NotificationCreated",
            Payload = "{}"
        }, cancellationToken);
    }

    private static AppDbContext CreateContext(Guid tenantId)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(Environment.GetEnvironmentVariable(ConnectionEnvName)!)
            .Options;
        return new AppDbContext(options, new TestTenantContext(tenantId), new NullAuditContext());
    }

    private static User CreateUser(Guid tenantId, string userName)
    {
        return new User
        {
            TenantId = tenantId,
            UserName = userName,
            NormalizedUserName = userName.ToUpperInvariant(),
            DisplayName = "EA-023 test user",
            PasswordHash = "test"
        };
    }

    private static async Task CleanupAsync(Guid tenantId)
    {
        await using var context = CreateContext(tenantId);
        await context.OutboxMessages.IgnoreQueryFilters()
            .Where(entity => entity.TenantId == tenantId)
            .ExecuteDeleteAsync();
        await context.Users.IgnoreQueryFilters()
            .Where(entity => entity.TenantId == tenantId)
            .ExecuteDeleteAsync();
        await context.Tenants.IgnoreQueryFilters()
            .Where(entity => entity.Id == tenantId)
            .ExecuteDeleteAsync();
    }

    private static Tenant CreateTenant(Guid tenantId) => new()
    {
        Id = tenantId,
        TenantId = tenantId,
        Code = $"ea023-{tenantId:N}",
        Name = "EA-023 test tenant",
        Status = TenantStatus.Active,
        StatusChangedAt = DateTimeOffset.UtcNow,
        InitializationStep = "Completed",
        InitializationProgress = 100,
        InitializedAt = DateTimeOffset.UtcNow
    };

    private sealed class SqlServerFactAttribute : FactAttribute
    {
        public SqlServerFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionEnvName)))
            {
                Skip = $"Set {ConnectionEnvName} to run SQL Server integration tests.";
            }
        }
    }

    private sealed class TestCurrentUserService : ICurrentUserService
    {
        public TestCurrentUserService(Guid tenantId)
        {
            TenantId = tenantId;
        }

        public bool IsAuthenticated => true;
        public Guid? UserId => null;
        public Guid? TenantId { get; }
        public Guid? DepartmentId => null;
        public string? SessionId => null;
        public string? Username => null;
        public IReadOnlyCollection<string> Roles => [];
        public IReadOnlyCollection<string> PermissionCodes => [];
        public bool IsSuperAdmin => false;
        public bool IsCurrentUserSuperAdmin() => false;
        public bool IsCurrentUserAdmin() => false;
        public bool CanManageBuiltinResources() => false;
        public bool HasPermission(string permissionCode) => false;
    }

    private sealed class TestTenantContext : ITenantContext
    {
        public TestTenantContext(Guid tenantId)
        {
            TenantId = tenantId;
        }

        public Guid? TenantId { get; }
        public string? Source => "Test";
        public bool IsResolved => true;
        public bool IsSuperAdmin => false;
        public bool IsSystemScopeActive => false;
        public bool IsHttpRequest => false;
        public void SetTenant(Guid tenantId, string source) { }
        public void MarkAsSuperAdmin(bool isSuperAdmin) { }
        public void MarkAsHttpRequest() { }
    }
}
