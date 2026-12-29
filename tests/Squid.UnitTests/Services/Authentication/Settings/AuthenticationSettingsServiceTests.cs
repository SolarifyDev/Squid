using System.Linq;
using System.Linq.Expressions;
using System.Text.Json;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authentication.Settings;
using Squid.Core.Services.Authentication.TwoFactor;
using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Core.Services.Events;
using Squid.Message.Commands.Authentication;
using Squid.Message.Constants;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Account;
using Squid.Message.Models.Events;

namespace Squid.UnitTests.Services.Authentication.Settings;

public sealed class AuthenticationSettingsServiceTests : IDisposable
{
    private static readonly DateTimeOffset InitialUtc = DateTimeOffset.Parse("2026-12-22T05:30:00Z");

    private readonly SquidDbContext _db;
    private readonly EfRepository _repository;
    private readonly Mock<IMfaSecretProtector> _secretProtector = new();
    private readonly Mock<IMfaFactorVerificationService> _mfaService = new();
    private readonly Mock<IEventService> _eventService = new();
    private readonly ITwoFactorFactorProviderRegistry _providerRegistry = new TwoFactorFactorProviderRegistry([new TotpFactorProvider()]);
    private readonly FakeTimeProvider _time = new(InitialUtc);
    private readonly List<RecordEventRequest> _recordedEvents = [];
    private readonly AuthenticationSettingsService _sut;

    public AuthenticationSettingsServiceTests()
    {
        var options = new DbContextOptionsBuilder<SquidDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        _db = new SquidDbContext(options);
        _repository = new EfRepository(_db);

        _secretProtector.Setup(p => p.IsMasterKeyReady()).Returns(true);
        _mfaService
            .Setup(m => m.ExecuteWithVerifiedActiveFactorAsync(
                It.IsAny<int>(),
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task>>(),
                It.IsAny<CancellationToken>()))
            .Returns((int _, string _, Func<CancellationToken, Task> action, CancellationToken token) => action(token));
        _eventService
            .Setup(e => e.RecordAsync(It.IsAny<RecordEventRequest>(), It.IsAny<CancellationToken>()))
            .Callback<RecordEventRequest, CancellationToken>((req, _) => _recordedEvents.Add(req))
            .Returns(Task.CompletedTask);

        _sut = new AuthenticationSettingsService(
            _repository,
            _db,
            _secretProtector.Object,
            _mfaService.Object,
            _eventService.Object,
            _providerRegistry,
            _time);
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetAsync_WhenNoRowExists_ReturnsDefaultPolicyAndAccurateCounts(bool masterKeyReady)
    {
        _secretProtector.Setup(p => p.IsMasterKeyReady()).Returns(masterKeyReady);
        await SeedUsersAndMfaAsync();

        var dto = await _sut.GetAsync(callerUserId: 1);

        dto.RequireTwoFactor.ShouldBeFalse();
        dto.TwoFactorPolicyVersion.ShouldBe(0);
        dto.TwoFactorEnforcedAt.ShouldBeNull();
        dto.MasterKeyReady.ShouldBe(masterKeyReady);
        dto.CallerMfaEnabled.ShouldBeTrue();
        dto.TotalInteractiveUserCount.ShouldBe(4);
        dto.EnrolledUserCount.ShouldBe(2);
        dto.SupportedFactorTypes.ShouldContain(MfaFactorTypes.Totp);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)] // pending enrollment only (EnabledAt == null)
    [InlineData(4)] // interactive user with no MFA row
    public async Task GetAsync_CallerWithoutActiveMfa_ReportsCallerMfaEnabledFalse(int callerUserId)
    {
        await SeedUsersAndMfaAsync();

        var dto = await _sut.GetAsync(callerUserId);

        dto.CallerMfaEnabled.ShouldBeFalse();
    }

    [Fact]
    public async Task UpdateAsync_NullCommand_ThrowsArgumentNullException()
    {
        await Should.ThrowAsync<ArgumentNullException>(() => _sut.UpdateAsync(1, null));
    }

    [Fact]
    public async Task UpdateAsync_Enable_WhenMasterKeyNotReady_FailsClosedWithoutCallingSaveChanges()
    {
        var mockRepo = new Mock<IRepository>();
        var mockUow = new Mock<IUnitOfWork>();
        var mockProtector = new Mock<IMfaSecretProtector>();
        var mockMfa = new Mock<IMfaFactorVerificationService>();
        var mockEvents = new Mock<IEventService>();

        mockProtector.Setup(p => p.EnsureMasterKeyReady()).Throws(new MfaMasterKeyRequiredException());

        var service = new AuthenticationSettingsService(
            mockRepo.Object,
            mockUow.Object,
            mockProtector.Object,
            mockMfa.Object,
            mockEvents.Object,
            _providerRegistry,
            _time);

        await Should.ThrowAsync<MfaMasterKeyRequiredException>(() => service.UpdateAsync(1, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = true,
            OperatorVerificationCode = "123456"
        }));

        mockMfa.Verify(m => m.ExecuteWithVerifiedActiveFactorAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<Func<CancellationToken, Task>>(), It.IsAny<CancellationToken>()), Times.Never);
        mockUow.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
        mockEvents.Verify(e => e.RecordAsync(It.IsAny<RecordEventRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UpdateAsync_Enable_WhenCallerNotEnrolled_ThrowsMfaNotEnrolledWithoutSaving()
    {
        var mockRepo = new Mock<IRepository>();
        var mockUow = new Mock<IUnitOfWork>();
        var mockProtector = new Mock<IMfaSecretProtector>();
        var mockMfa = new Mock<IMfaFactorVerificationService>();
        var mockEvents = new Mock<IEventService>();

        mockMfa
            .Setup(m => m.ExecuteWithVerifiedActiveFactorAsync(1, "123456", It.IsAny<Func<CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new MfaNotEnrolledException());

        var service = new AuthenticationSettingsService(
            mockRepo.Object,
            mockUow.Object,
            mockProtector.Object,
            mockMfa.Object,
            mockEvents.Object,
            _providerRegistry,
            _time);

        await Should.ThrowAsync<MfaNotEnrolledException>(() => service.UpdateAsync(1, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = true,
            OperatorVerificationCode = "123456"
        }));

        mockProtector.Verify(p => p.EnsureMasterKeyReady(), Times.Once);
        mockUow.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
        mockEvents.Verify(e => e.RecordAsync(It.IsAny<RecordEventRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UpdateAsync_Enable_WhenTotpInvalid_ThrowsMfaVerificationFailedWithoutSaving()
    {
        var mockRepo = new Mock<IRepository>();
        var mockUow = new Mock<IUnitOfWork>();
        var mockProtector = new Mock<IMfaSecretProtector>();
        var mockMfa = new Mock<IMfaFactorVerificationService>();
        var mockEvents = new Mock<IEventService>();

        mockMfa
            .Setup(m => m.ExecuteWithVerifiedActiveFactorAsync(1, "000000", It.IsAny<Func<CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new MfaVerificationFailedException());

        var service = new AuthenticationSettingsService(
            mockRepo.Object,
            mockUow.Object,
            mockProtector.Object,
            mockMfa.Object,
            mockEvents.Object,
            _providerRegistry,
            _time);

        await Should.ThrowAsync<MfaVerificationFailedException>(() => service.UpdateAsync(1, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = true,
            OperatorVerificationCode = "000000"
        }));

        mockUow.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
        mockEvents.Verify(e => e.RecordAsync(It.IsAny<RecordEventRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UpdateAsync_Enable_CreatesSingletonRow_IncrementsVersion_SetsEnforcedAt_AndAuditsWithoutLeakingTotpCode()
    {
        await SeedUsersAndMfaAsync();
        const string operatorCode = "849201";
        var saveCount = 0;
        _db.SavingChanges += (_, _) => saveCount++;

        var dto = await _sut.UpdateAsync(callerUserId: 1, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = true,
            OperatorVerificationCode = operatorCode
        });

        saveCount.ShouldBe(1);
        dto.RequireTwoFactor.ShouldBeTrue();
        dto.TwoFactorPolicyVersion.ShouldBe(1);
        dto.TwoFactorEnforcedAt.ShouldBe(InitialUtc);
        dto.MasterKeyReady.ShouldBeTrue();
        dto.CallerMfaEnabled.ShouldBeTrue();
        dto.TotalInteractiveUserCount.ShouldBe(4);
        dto.EnrolledUserCount.ShouldBe(2);
        dto.SupportedFactorTypes.ShouldContain(MfaFactorTypes.Totp);

        var persisted = await _db.Set<AuthenticationSettings>().SingleAsync(s => s.Id == AuthenticationSettings.SingletonId);
        persisted.RequireTwoFactor.ShouldBeTrue();
        persisted.TwoFactorPolicyVersion.ShouldBe(1);
        persisted.TwoFactorEnforcedAt.ShouldBe(InitialUtc);

        _secretProtector.Verify(p => p.EnsureMasterKeyReady(), Times.Once);
        _mfaService.Verify(m => m.ExecuteWithVerifiedActiveFactorAsync(1, operatorCode, It.IsAny<Func<CancellationToken, Task>>(), It.IsAny<CancellationToken>()), Times.Once);

        _recordedEvents.Count.ShouldBe(1);
        var audit = _recordedEvents[0];
        audit.Category.ShouldBe(EventCategory.TwoFactorPolicyChanged);
        audit.SpaceId.ShouldBe(0);
        audit.DocumentId.ShouldBe(AuthenticationSettings.SingletonId);

        var refsJson = JsonSerializer.Serialize(audit.References);
        refsJson.ShouldNotContain(operatorCode);
        var refs = audit.References.ShouldBeOfType<DocumentEventReferences>();
        refs.DocumentType.ShouldBe(nameof(AuthenticationSettings));
        refs.DocumentId.ShouldBe(AuthenticationSettings.SingletonId);
        refs.Changes.ShouldContain(c => c.Field == nameof(AuthenticationSettingsDto.RequireTwoFactor) && c.OldValue == "False" && c.NewValue == "True");
        refs.Changes.ShouldContain(c => c.Field == nameof(AuthenticationSettingsDto.TwoFactorPolicyVersion) && c.OldValue == "0" && c.NewValue == "1");
    }

    [Fact]
    public async Task UpdateAsync_Enable_WhenAlreadyEnabled_DoesNotIncrementPolicyVersionChangeEnforcedAtOrEmitAudit()
    {
        await _sut.UpdateAsync(1, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = true,
            OperatorVerificationCode = "111222"
        });

        _recordedEvents.Clear();
        _time.Advance(TimeSpan.FromHours(2));

        var dto = await _sut.UpdateAsync(1, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = true,
            OperatorVerificationCode = "333444"
        });

        dto.RequireTwoFactor.ShouldBeTrue();
        dto.TwoFactorPolicyVersion.ShouldBe(1);
        dto.TwoFactorEnforcedAt.ShouldBe(InitialUtc);
        _recordedEvents.ShouldBeEmpty();
    }

    [Fact]
    public async Task UpdateAsync_Disable_RequiresTotpVerification_AndLeavesPolicyUnchangedOnFailure()
    {
        await _sut.UpdateAsync(1, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = true,
            OperatorVerificationCode = "111222"
        });

        _recordedEvents.Clear();
        _mfaService
            .Setup(m => m.ExecuteWithVerifiedActiveFactorAsync(1, "999999", It.IsAny<Func<CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new MfaVerificationFailedException());

        await Should.ThrowAsync<MfaVerificationFailedException>(() => _sut.UpdateAsync(1, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = false,
            OperatorVerificationCode = "999999"
        }));

        var current = await _sut.GetAsync(1);
        current.RequireTwoFactor.ShouldBeTrue();
        current.TwoFactorPolicyVersion.ShouldBe(1);
        _recordedEvents.ShouldBeEmpty();
    }

    [Fact]
    public async Task UpdateAsync_Disable_SetsRequireFalse_ClearsEnforcedAt_PreservesPolicyVersion_AndRecordsAuditEvent()
    {
        await _sut.UpdateAsync(1, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = true,
            OperatorVerificationCode = "111222"
        });

        _secretProtector.Invocations.Clear();
        _recordedEvents.Clear();

        const string disableCode = "774411";

        var dto = await _sut.UpdateAsync(1, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = false,
            OperatorVerificationCode = disableCode
        });

        dto.RequireTwoFactor.ShouldBeFalse();
        dto.TwoFactorPolicyVersion.ShouldBe(2);
        dto.TwoFactorEnforcedAt.ShouldBeNull();

        _secretProtector.Verify(p => p.EnsureMasterKeyReady(), Times.Never);
        _mfaService.Verify(m => m.ExecuteWithVerifiedActiveFactorAsync(1, disableCode, It.IsAny<Func<CancellationToken, Task>>(), It.IsAny<CancellationToken>()), Times.Once);

        _recordedEvents.Count.ShouldBe(1);
        var audit = _recordedEvents[0];
        audit.Category.ShouldBe(EventCategory.TwoFactorPolicyChanged);
        audit.SpaceId.ShouldBe(0);
        audit.DocumentId.ShouldBe(AuthenticationSettings.SingletonId);

        var refsJson = JsonSerializer.Serialize(audit.References);
        refsJson.ShouldNotContain(disableCode);
        var refs = audit.References.ShouldBeOfType<DocumentEventReferences>();
        refs.DocumentType.ShouldBe(nameof(AuthenticationSettings));
        refs.DocumentId.ShouldBe(AuthenticationSettings.SingletonId);
        refs.Changes.ShouldContain(c => c.Field == nameof(AuthenticationSettingsDto.RequireTwoFactor) && c.OldValue == "True" && c.NewValue == "False");
        refs.Changes.ShouldContain(c => c.Field == nameof(AuthenticationSettingsDto.TwoFactorPolicyVersion) && c.OldValue == "1" && c.NewValue == "2");
    }

    [Fact]
    public async Task UpdateAsync_ReEnableAfterDisable_IncrementsPolicyVersionAndUpdatesEnforcedAt()
    {
        await _sut.UpdateAsync(1, new UpdateAuthenticationSettingsCommand { RequireTwoFactor = true, OperatorVerificationCode = "111222" });
        await _sut.UpdateAsync(1, new UpdateAuthenticationSettingsCommand { RequireTwoFactor = false, OperatorVerificationCode = "222333" });

        _time.Advance(TimeSpan.FromDays(1));
        var reEnabledAt = _time.GetUtcNow();

        var dto = await _sut.UpdateAsync(1, new UpdateAuthenticationSettingsCommand { RequireTwoFactor = true, OperatorVerificationCode = "333444" });

        dto.RequireTwoFactor.ShouldBeTrue();
        dto.TwoFactorPolicyVersion.ShouldBe(3);
        dto.TwoFactorEnforcedAt.ShouldBe(reEnabledAt);
    }

    [Fact]
    public async Task UpdateAsync_DbUpdateConcurrencyException_DetachesRowAndThrowsConcurrentChangeException()
    {
        var existingRow = new AuthenticationSettings { Id = AuthenticationSettings.SingletonId, RequireTwoFactor = false };
        var mockRepo = CreateRepositoryWithRow(existingRow);
        var mockUow = new Mock<IUnitOfWork>();
        var mockEvents = new Mock<IEventService>();

        mockUow
            .Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DbUpdateConcurrencyException("stale row"));

        var service = new AuthenticationSettingsService(
            mockRepo.Object,
            mockUow.Object,
            _secretProtector.Object,
            _mfaService.Object,
            mockEvents.Object,
            _providerRegistry,
            _time);

        await Should.ThrowAsync<AuthenticationSettingsConcurrentChangeException>(() => service.UpdateAsync(1, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = true,
            OperatorVerificationCode = "123456"
        }));

        mockRepo.Verify(r => r.ClearChangeTracker(), Times.Once);
        mockEvents.Verify(e => e.RecordAsync(It.Is<RecordEventRequest>(r => r.Category == EventCategory.TwoFactorPolicyChanged), It.IsAny<CancellationToken>()), Times.Once);
        mockUow.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UpdateAsync_PostgresUniqueViolation_ClearsChangeTrackerAndThrowsConcurrentChangeException()
    {
        var mockRepo = CreateRepositoryWithRow(null);
        var mockUow = new Mock<IUnitOfWork>();
        var mockEvents = new Mock<IEventService>();

        var uniqueViolation = new DbUpdateException(
            "duplicate singleton insert",
            new PostgresException("duplicate key", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation, tableName: "authentication_settings"));

        mockUow
            .Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(uniqueViolation);

        var service = new AuthenticationSettingsService(
            mockRepo.Object,
            mockUow.Object,
            _secretProtector.Object,
            _mfaService.Object,
            mockEvents.Object,
            _providerRegistry,
            _time);

        await Should.ThrowAsync<AuthenticationSettingsConcurrentChangeException>(() => service.UpdateAsync(1, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = true,
            OperatorVerificationCode = "123456"
        }));

        mockRepo.Verify(r => r.ClearChangeTracker(), Times.Once);
        mockEvents.Verify(e => e.RecordAsync(It.Is<RecordEventRequest>(r => r.Category == EventCategory.TwoFactorPolicyChanged), It.IsAny<CancellationToken>()), Times.Once);
        mockUow.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetAsync_ReflectsRegisteredFactorProvidersWithoutHardcodingTotp()
    {
        var customProvider = new Mock<ITwoFactorFactorProvider>();
        customProvider.SetupGet(p => p.FactorType).Returns("webauthn");
        var customRegistry = new TwoFactorFactorProviderRegistry([customProvider.Object]);
        var service = new AuthenticationSettingsService(
            _repository,
            _db,
            _secretProtector.Object,
            _mfaService.Object,
            _eventService.Object,
            customRegistry,
            _time);

        var dto = await service.GetAsync(1);

        dto.SupportedFactorTypes.ShouldBe(["webauthn"]);
    }

    [Fact]
    public async Task UpdateAsync_IncludeAndExcludeLists_PersistNormalizedSortedLists_AuditDiff_AndSupportMovingAndClearing()
    {
        await SeedUsersAndMfaAsync();

        // Global OFF + include alice (2) and carol (4) with duplicates/unsorted order + exclude bob (3) and disabled user (7).
        var first = await _sut.UpdateAsync(callerUserId: 1, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = false,
            IncludedUserIds = [4, 2, 4],
            ExcludedUserIds = [7, 3],
            OperatorVerificationCode = "123456"
        });

        first.RequireTwoFactor.ShouldBeFalse();
        first.TwoFactorPolicyVersion.ShouldBe(1);
        first.TwoFactorEnforcedAt.ShouldBeNull();
        first.IncludedUserIds.ShouldBe([2, 4]);
        first.ExcludedUserIds.ShouldBe([3, 7]);
        _secretProtector.Verify(p => p.EnsureMasterKeyReady(), Times.Once);

        _recordedEvents.Count.ShouldBe(1);
        var firstRefs = _recordedEvents[0].References.ShouldBeOfType<DocumentEventReferences>();
        firstRefs.Changes.ShouldContain(c => c.Field == nameof(AuthenticationSettingsDto.IncludedUserIds) && c.OldValue == "[]" && c.NewValue == "[2,4]");
        firstRefs.Changes.ShouldContain(c => c.Field == nameof(AuthenticationSettingsDto.ExcludedUserIds) && c.OldValue == "[]" && c.NewValue == "[3,7]");

        // No-op when sending equivalent unsorted/duplicate lists.
        _recordedEvents.Clear();
        var noOp = await _sut.UpdateAsync(callerUserId: 1, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = false,
            IncludedUserIds = [2, 4],
            ExcludedUserIds = [3, 7],
            OperatorVerificationCode = "222333"
        });
        noOp.TwoFactorPolicyVersion.ShouldBe(1);
        _recordedEvents.ShouldBeEmpty();

        // Partial update (ExcludedUserIds omitted -> preserved) and move/clear with both lists.
        var partial = await _sut.UpdateAsync(callerUserId: 1, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = false,
            IncludedUserIds = [2],
            ExcludedUserIds = null,
            OperatorVerificationCode = "333444"
        });
        partial.IncludedUserIds.ShouldBe([2]);
        partial.ExcludedUserIds.ShouldBe([3, 7]);
        partial.TwoFactorPolicyVersion.ShouldBe(2);

        // Move user 3 from exclude to include in one atomic request and clear remaining excludes.
        var moved = await _sut.UpdateAsync(callerUserId: 1, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = true,
            IncludedUserIds = [2, 3],
            ExcludedUserIds = [],
            OperatorVerificationCode = "444555"
        });
        moved.RequireTwoFactor.ShouldBeTrue();
        moved.IncludedUserIds.ShouldBe([2, 3]);
        moved.ExcludedUserIds.ShouldBeEmpty();
        moved.TwoFactorPolicyVersion.ShouldBe(3);
    }

    [Fact]
    public async Task UpdateAsync_IncludeWhenMasterKeyNotReady_FailsClosedBeforeOperatorMfa()
    {
        await SeedUsersAndMfaAsync();
        _secretProtector.Setup(p => p.EnsureMasterKeyReady()).Throws(new MfaMasterKeyRequiredException());

        await Should.ThrowAsync<MfaMasterKeyRequiredException>(() => _sut.UpdateAsync(1, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = false,
            IncludedUserIds = [2],
            OperatorVerificationCode = "123456"
        }));

        _mfaService.Verify(m => m.ExecuteWithVerifiedActiveFactorAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<Func<CancellationToken, Task>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UpdateAsync_InvalidOverlapUnknownOrNonInteractiveUsers_FailsBeforeOperatorMfa()
    {
        await SeedUsersAndMfaAsync();

        // Seed user 3 in exclude list first.
        await _sut.UpdateAsync(1, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = false,
            ExcludedUserIds = [3],
            OperatorVerificationCode = "111111"
        });
        _mfaService.Invocations.Clear();

        // Overlap within same payload.
        await Should.ThrowAsync<ValidationException>(() => _sut.UpdateAsync(1, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = false,
            IncludedUserIds = [2],
            ExcludedUserIds = [2],
            OperatorVerificationCode = "123456"
        }));

        // Overlap with existing persisted excluded user when ExcludedUserIds is omitted.
        await Should.ThrowAsync<ValidationException>(() => _sut.UpdateAsync(1, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = false,
            IncludedUserIds = [3],
            ExcludedUserIds = null,
            OperatorVerificationCode = "123456"
        }));

        // Unknown user ID.
        await Should.ThrowAsync<ValidationException>(() => _sut.UpdateAsync(1, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = false,
            IncludedUserIds = [999],
            OperatorVerificationCode = "123456"
        }));

        // System account (id 5) and service account (id 6) are rejected.
        await Should.ThrowAsync<MfaNotSupportedForAccountException>(() => _sut.UpdateAsync(1, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = false,
            IncludedUserIds = [5],
            OperatorVerificationCode = "123456"
        }));

        await Should.ThrowAsync<MfaNotSupportedForAccountException>(() => _sut.UpdateAsync(1, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = false,
            ExcludedUserIds = [6],
            OperatorVerificationCode = "123456"
        }));

        _mfaService.Verify(m => m.ExecuteWithVerifiedActiveFactorAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<Func<CancellationToken, Task>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UpdateAsync_ExpectedPolicyVersionMismatch_ThrowsConflictBeforeConsumingTotp()
    {
        await SeedUsersAndMfaAsync();

        var initial = await _sut.UpdateAsync(1, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = false,
            IncludedUserIds = [2],
            ExpectedPolicyVersion = 0,
            OperatorVerificationCode = "111222"
        });
        initial.TwoFactorPolicyVersion.ShouldBe(1);

        _mfaService.Invocations.Clear();

        await Should.ThrowAsync<AuthenticationSettingsConcurrentChangeException>(() => _sut.UpdateAsync(1, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = false,
            IncludedUserIds = [3],
            ExpectedPolicyVersion = 0,
            OperatorVerificationCode = "222333"
        }));

        _mfaService.Verify(m => m.ExecuteWithVerifiedActiveFactorAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<Func<CancellationToken, Task>>(), It.IsAny<CancellationToken>()), Times.Never);

        var current = await _sut.GetAsync(1);
        current.TwoFactorPolicyVersion.ShouldBe(1);
        current.IncludedUserIds.ShouldBe([2]);

        var updated = await _sut.UpdateAsync(1, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = false,
            IncludedUserIds = [2, 3],
            ExpectedPolicyVersion = 1,
            OperatorVerificationCode = "333444"
        });
        updated.TwoFactorPolicyVersion.ShouldBe(2);
        updated.IncludedUserIds.ShouldBe([2, 3]);
    }

    private static Mock<IRepository> CreateRepositoryWithRow(AuthenticationSettings existingRow)
    {
        var rows = existingRow == null ? Array.Empty<AuthenticationSettings>() : new[] { existingRow };
        var mockRepo = new Mock<IRepository>();

        mockRepo
            .Setup(r => r.Query<AuthenticationSettings>(It.IsAny<Expression<Func<AuthenticationSettings, bool>>>()))
            .Returns((Expression<Func<AuthenticationSettings, bool>> predicate) => rows.AsQueryable().Where(predicate).BuildMock());

        return mockRepo;
    }

    private async Task SeedUsersAndMfaAsync()
    {
        var users = new[]
        {
            CreateUser(1, "admin", isSystem: false, isService: false, isDisabled: false),
            CreateUser(2, "alice", isSystem: false, isService: false, isDisabled: false),
            CreateUser(3, "bob", isSystem: false, isService: false, isDisabled: false),
            CreateUser(4, "carol", isSystem: false, isService: false, isDisabled: false),
            CreateUser(5, "system", isSystem: true, isService: false, isDisabled: false),
            CreateUser(6, "ci-bot", isSystem: false, isService: true, isDisabled: false),
            CreateUser(7, "departed", isSystem: false, isService: false, isDisabled: true)
        };

        var mfaRows = new[]
        {
            CreateMfa(1, enabledAt: InitialUtc),  // interactive + active
            CreateMfa(2, enabledAt: InitialUtc),  // interactive + active
            CreateMfa(3, enabledAt: null),        // interactive + pending only
            CreateMfa(5, enabledAt: InitialUtc),  // system user (must not count)
            CreateMfa(6, enabledAt: InitialUtc),  // service account (must not count)
            CreateMfa(7, enabledAt: InitialUtc)   // disabled user (must not count)
        };

        _db.Set<UserAccount>().AddRange(users);
        _db.Set<UserAccountMfa>().AddRange(mfaRows);
        await _db.SaveChangesAsync();
    }

    private static UserAccount CreateUser(int id, string name, bool isSystem, bool isService, bool isDisabled) => new()
    {
        Id = id,
        UserName = name,
        NormalizedUserName = name.ToUpperInvariant(),
        DisplayName = name,
        PasswordHash = "hash",
        IsSystem = isSystem,
        IsService = isService,
        IsDisabled = isDisabled
    };

    private static UserAccountMfa CreateMfa(int userId, DateTimeOffset? enabledAt) => new()
    {
        UserAccountId = userId,
        FactorType = MfaFactorTypes.Totp,
        SecretCiphertext = enabledAt != null ? "enc-secret" : null,
        PendingSecretCiphertext = enabledAt == null ? "enc-pending" : null,
        EnabledAt = enabledAt,
        UpdatedAt = InitialUtc
    };
}
