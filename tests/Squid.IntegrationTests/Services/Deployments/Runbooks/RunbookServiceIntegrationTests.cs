using Autofac;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Common;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Core.Services.Events;
using Squid.Core.Services.Security;
using Squid.Core.Settings.Security;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Enums;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Models.Deployments.Snapshots;
using Squid.Message.Requests.Events;
using Squid.Message.Requests.Deployments.Runbook;
using SquidProject = Squid.Core.Persistence.Entities.Deployments.Project;
using SquidVariable = Squid.Core.Persistence.Entities.Deployments.Variable;

namespace Squid.IntegrationTests.Services.Deployments.Runbooks;

public class RunbookServiceIntegrationTests : IntegrationTestBase<RunbookServiceIntegrationTests>
{
    public RunbookServiceIntegrationTests()
        : base("_runbook_domain_service_v2_", "squid_it_runbook_domain_service_v2_20261105")
    {
    }

    [Fact]
    public async Task Create_PreallocatesOwnedAggregateAndRecordsOneCreatedAudit()
    {
        await Run<SquidDbContext>(async db =>
        {
            var project = await SeedProjectAsync(db);
            await Run<IRunbookService, SquidDbContext>(async (service, serviceDb) =>
            {
                var command = CreateCommand(project, "  Payment Recovery  ", "  handles failures  ", " recovery ", "RECOVERY", " ");
                var result = await service.CreateRunbookAsync(command);

                // The service and this check share the isolated request scope, so
                // the audit rows written after the business save are visible here.
                var runbookEvents = (await serviceDb.Set<Squid.Core.Persistence.Entities.Events.Event>()
                        .OrderBy(e => e.Id)
                        .ToListAsync())
                    .Where(e =>
                    {
                        using var doc = System.Text.Json.JsonDocument.Parse(e.ReferencesJson);
                        return doc.RootElement.TryGetProperty("DocumentType", out var documentType)
                               && documentType.GetString() == "Runbook";
                    })
                    .ToList();

                runbookEvents.Count(e => e.Category == EventCategory.DocumentCreated).ShouldBe(1);
                var createdEvent = runbookEvents.Single(e => e.Category == EventCategory.DocumentCreated);
                runbookEvents.Count(e => e.Category == EventCategory.DocumentModified).ShouldBe(0);
                createdEvent.ProjectId.ShouldBe(project.Id);
                AssertDocumentReference(createdEvent.ReferencesJson, "Runbook", result.Id, "Payment Recovery");

                db.ChangeTracker.Clear();

                var runbook = await db.Set<Runbook>().SingleAsync(r => r.Id == result.Id);
                var process = await db.Set<DeploymentProcess>().SingleAsync(p => p.Id == runbook.ProcessId);
                var variableSet = await db.Set<VariableSet>().SingleAsync(v => v.Id == runbook.VariableSetId);

                runbook.Name.ShouldBe("Payment Recovery");
                runbook.Description.ShouldBe("handles failures");
                runbook.TagsJson.ShouldBe("[\"recovery\"]");
                process.ProjectId.ShouldBe(project.Id);
                process.SpaceId.ShouldBe(project.SpaceId);
                process.ProcessKind.ShouldBe(DeploymentProcessKind.Runbook);
                process.OwnerId.ShouldBe(runbook.Id);
                variableSet.SpaceId.ShouldBe(project.SpaceId);
                variableSet.OwnerType.ShouldBe(VariableSetOwnerType.Runbook);
                variableSet.OwnerId.ShouldBe(runbook.Id);
                variableSet.Id.ShouldBe(runbook.VariableSetId);
                result.ProcessId.ShouldBe(runbook.ProcessId);
                result.Tags.ShouldBe(new[] { "recovery" });

                var projectProcess = await db.Set<DeploymentProcess>()
                    .SingleAsync(p => p.Id == project.DeploymentProcessId);
                projectProcess.ProcessKind.ShouldBe(DeploymentProcessKind.ProjectDeployment);
                projectProcess.OwnerId.ShouldBeNull();
                projectProcess.Id.ShouldNotBe(runbook.ProcessId);
            });
        });
    }

    [Fact]
    public async Task UpdateRecordsOneModifiedAuditAndPreservesIdentity()
    {
        await Run<SquidDbContext>(async db =>
        {
            var project = await SeedProjectAsync(db);

            await Run<IRunbookService, SquidDbContext>(async (service, serviceDb) =>
            {
                var created = await service.CreateRunbookAsync(CreateCommand(project, "Audit Before"));
                var updated = await service.UpdateRunbookAsync(new UpdateRunbookCommand
                {
                    Id = created.Id,
                    ProjectId = project.Id,
                    SpaceId = project.SpaceId,
                    Runbook = new UpdateRunbookModel
                    {
                        Name = "Audit After",
                        Tags = new List<string> { "audit" }
                    }
                });

                var runbookEvents = (await serviceDb.Set<Squid.Core.Persistence.Entities.Events.Event>()
                        .OrderBy(e => e.Id)
                        .ToListAsync())
                    .Where(e =>
                    {
                        using var doc = System.Text.Json.JsonDocument.Parse(e.ReferencesJson);
                        return doc.RootElement.TryGetProperty("DocumentType", out var documentType)
                               && documentType.GetString() == "Runbook";
                    })
                    .ToList();

                runbookEvents.Count(e => e.Category == EventCategory.DocumentCreated).ShouldBe(1);
                runbookEvents.Count(e => e.Category == EventCategory.DocumentModified).ShouldBe(1);
                var modifiedEvent = runbookEvents.Single(e => e.Category == EventCategory.DocumentModified);
                modifiedEvent.ProjectId.ShouldBe(project.Id);
                AssertDocumentReference(modifiedEvent.ReferencesJson, "Runbook", created.Id, "Audit After");
                updated.Id.ShouldBe(created.Id);
                updated.ProcessId.ShouldBe(created.ProcessId);
                updated.VariableSetId.ShouldBe(created.VariableSetId);
            });
        });
    }

    [Fact]
    public async Task Create_PreallocatesOwnedAggregateAndRecordsOneCreatedAudit_DetachedRead()
    {
        await Run<SquidDbContext>(async db =>
        {
            var project = await SeedProjectAsync(db);
            await Run<IRunbookService>(async service =>
            {
                await service.CreateRunbookAsync(CreateCommand(project, "Detached Read"));
            });

            db.ChangeTracker.Clear();
            var runbookEvents = (await db.Set<Squid.Core.Persistence.Entities.Events.Event>()
                    .OrderBy(e => e.Id)
                    .ToListAsync())
                .Where(e =>
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(e.ReferencesJson);
                    return doc.RootElement.TryGetProperty("DocumentType", out var documentType)
                           && documentType.GetString() == "Runbook";
                })
                .ToList();

            runbookEvents.Count(e => e.Category == EventCategory.DocumentCreated).ShouldBe(1);
        });
    }

    [Fact]
    public async Task Create_DuplicateNormalizedName_ThrowsStructuredConflictWithoutRows()
    {
        await Run<SquidDbContext>(async db =>
        {
            var project = await SeedProjectAsync(db);

            await Run<IRunbookService>(async service =>
            {
                await service.CreateRunbookAsync(CreateCommand(project, "Emergency Restore"));

                var exception = await Should.ThrowAsync<RunbookNameConflictException>(
                    () => service.CreateRunbookAsync(CreateCommand(project, "  emergency restore  ")));

                exception.Code.ShouldBe("runbook.name_conflict");
                exception.Field.ShouldBe("Name");
            });

            db.ChangeTracker.Clear();
            (await db.Set<Runbook>().CountAsync(r => r.ProjectId == project.Id)).ShouldBe(1);
            (await db.Set<DeploymentProcess>().CountAsync(
                p => p.ProjectId == project.Id && p.ProcessKind == DeploymentProcessKind.Runbook)).ShouldBe(1);
            (await db.Set<VariableSet>().CountAsync(
                v => v.SpaceId == project.SpaceId && v.OwnerType == VariableSetOwnerType.Runbook)).ShouldBe(1);
        });
    }

    [Fact]
    public async Task Update_PreservesOwnedIdentityAndNormalizesMetadata()
    {
        await Run<SquidDbContext>(async db =>
        {
            var project = await SeedProjectAsync(db);

            await Run<IRunbookService>(async service =>
            {
                var created = await service.CreateRunbookAsync(CreateCommand(project, "Before"));
                var updated = await service.UpdateRunbookAsync(new UpdateRunbookCommand
                {
                    Id = created.Id,
                    ProjectId = project.Id,
                    SpaceId = project.SpaceId,
                    Runbook = new UpdateRunbookModel
                    {
                        Name = "  After  ",
                        Description = "  updated  ",
                        Tags = new List<string> { " ops ", "OPS" }
                    }
                });

                updated.Id.ShouldBe(created.Id);
                updated.ProcessId.ShouldBe(created.ProcessId);
                updated.VariableSetId.ShouldBe(created.VariableSetId);
                updated.Name.ShouldBe("After");
                updated.Description.ShouldBe("updated");
                updated.Tags.ShouldBe(new[] { "ops" });
            });
        });
    }

    [Fact]
    public async Task Update_DuplicateNormalizedName_ThrowsAndPreservesExistingMetadata()
    {
        await Run<SquidDbContext>(async db =>
        {
            var project = await SeedProjectAsync(db);

            await Run<IRunbookService>(async service =>
            {
                var first = await service.CreateRunbookAsync(CreateCommand(project, "First"));
                var second = await service.CreateRunbookAsync(CreateCommand(project, "Second"));

                var exception = await Should.ThrowAsync<RunbookNameConflictException>(
                    () => service.UpdateRunbookAsync(new UpdateRunbookCommand
                    {
                        Id = second.Id,
                        ProjectId = project.Id,
                        SpaceId = project.SpaceId,
                        Runbook = new UpdateRunbookModel
                        {
                            Name = "  first  "
                        }
                    }));

                exception.Code.ShouldBe("runbook.name_conflict");

                db.ChangeTracker.Clear();
                var persisted = await db.Set<Runbook>().SingleAsync(r => r.Id == second.Id);
                persisted.Name.ShouldBe("Second");
            });
        });
    }

    [Fact]
    public async Task Copy_DeepCopiesProcessChildrenAndLeavesSourceIndependent()
    {
        await Run<SquidDbContext>(async db =>
        {
            var project = await SeedProjectAsync(db);
            var sourceId = 0;

            await Run<IRunbookService>(async service =>
            {
                var sourceDto = await service.CreateRunbookAsync(CreateCommand(project, "Source Runbook"));
                sourceId = sourceDto.Id;

                var variable = new SquidVariable { VariableSetId = sourceDto.VariableSetId, Name = "Message", Value = "copy me" };
                db.Add(variable);
                await db.SaveChangesAsync();
                db.Add(new VariableScope { VariableId = variable.Id, ScopeType = VariableScopeType.Environment, ScopeValue = "42" });
                await db.SaveChangesAsync();

                var step = await SeedStepAsync(db, sourceDto.ProcessId, 1, "First");
                var action = await SeedActionAsync(db, step.Id, 1, "Script");
                await SeedActionChildRowsAsync(db, action.Id);
                await AddStepWithChildrenAsync(db, sourceDto.ProcessId);
                db.ChangeTracker.Clear();

                var copied = await service.CopyRunbookAsync(new CopyRunbookCommand
                {
                    SourceRunbookId = sourceDto.Id,
                    ProjectId = project.Id,
                    SpaceId = project.SpaceId
                });

                copied.Id.ShouldNotBe(sourceDto.Id);
                copied.ProcessId.ShouldNotBe(sourceDto.ProcessId);
                copied.VariableSetId.ShouldNotBe(sourceDto.VariableSetId);
                copied.Name.ShouldBe("Source Runbook (copy)");

                db.ChangeTracker.Clear();

                var copiedVariable = await db.Set<SquidVariable>().SingleAsync(v => v.VariableSetId == copied.VariableSetId);
                copiedVariable.Id.ShouldNotBe(variable.Id);
                copiedVariable.Value.ShouldBe("copy me");
                var copiedScope = await db.Set<VariableScope>().SingleAsync(s => s.VariableId == copiedVariable.Id);
                copiedScope.ScopeType.ShouldBe(VariableScopeType.Environment);
                copiedScope.ScopeValue.ShouldBe("42");

                var sourceSteps = await db.Set<DeploymentStep>()
                    .Where(s => s.ProcessId == sourceDto.ProcessId)
                    .OrderBy(s => s.StepOrder)
                    .ToListAsync();
                var copiedSteps = await db.Set<DeploymentStep>()
                    .Where(s => s.ProcessId == copied.ProcessId)
                    .OrderBy(s => s.StepOrder)
                    .ToListAsync();
                copiedSteps.Count.ShouldBe(sourceSteps.Count);
                copiedSteps.Select(s => s.Name).ShouldBe(sourceSteps.Select(s => s.Name));
                copiedSteps.Select(s => s.Id).ShouldNotBe(sourceSteps.Select(s => s.Id));

                var sourceActions = await db.Set<DeploymentAction>()
                    .Where(a => sourceSteps.Select(s => s.Id).Contains(a.StepId))
                    .OrderBy(a => a.ActionOrder)
                    .ToListAsync();
                var copiedActions = await db.Set<DeploymentAction>()
                    .Where(a => copiedSteps.Select(s => s.Id).Contains(a.StepId))
                    .OrderBy(a => a.ActionOrder)
                    .ToListAsync();
                copiedActions.Count.ShouldBe(sourceActions.Count);
                copiedActions.Select(a => a.Name).ShouldBe(sourceActions.Select(a => a.Name));

                (await db.Set<DeploymentStepProperty>().CountAsync(
                    p => copiedSteps.Select(s => s.Id).Contains(p.StepId))).ShouldBe(1);
                (await db.Set<DeploymentActionProperty>().CountAsync(
                    p => copiedActions.Select(a => a.Id).Contains(p.ActionId))).ShouldBe(2);
                (await db.Set<ActionEnvironment>().CountAsync(
                    s => copiedActions.Select(a => a.Id).Contains(s.ActionId))).ShouldBe(2);
                (await db.Set<ActionExcludedEnvironment>().CountAsync(
                    s => copiedActions.Select(a => a.Id).Contains(s.ActionId))).ShouldBe(2);
                (await db.Set<ActionChannel>().CountAsync(
                    s => copiedActions.Select(a => a.Id).Contains(s.ActionId))).ShouldBe(2);
                (await db.Set<ActionMachineRole>().CountAsync(
                    s => copiedActions.Select(a => a.Id).Contains(s.ActionId))).ShouldBe(2);

                copiedSteps[0].Name = "Changed copy";
                await db.SaveChangesAsync();
                db.ChangeTracker.Clear();

                (await db.Set<DeploymentStep>().SingleAsync(s => s.Id == sourceSteps[0].Id))
                    .Name.ShouldBe("First");
            });

            db.ChangeTracker.Clear();
            var source = await db.Set<Runbook>().SingleAsync(r => r.Id == sourceId);
            var source1 = await db.Set<DeploymentStep>().SingleAsync(s => s.ProcessId == source.ProcessId && s.StepOrder == 1);
            source1.Name.ShouldBe("First");
        });
    }

    [Fact]
    public async Task CopyRunbook_ReEncryptsSensitiveVariablesForTargetVariableSet()
    {
        var v3Config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Security:VariableEncryption:MasterKey"] = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray()),
                ["Security:VariableEncryption:WriteFormat"] = "V3"
            })
            .Build();
        var v3Encryption = new VariableEncryptionService(new SecuritySetting(v3Config));

        await Run<SquidDbContext>(async db =>
        {
            var project = await SeedProjectAsync(db);

            await Run<IRunbookService, IVariableEncryptionService>(async (service, encryption) =>
            {
                var sourceDto = await service.CreateRunbookAsync(CreateCommand(project, "Secret Runbook"));
                const string plaintext = "super-secret-runbook-password-!@#";
                var sourceContext = new EncryptionContext(EncryptionPurposes.Variable, sourceDto.VariableSetId);
                var sourceCiphertext = encryption.Encrypt(plaintext, sourceContext);

                db.Add(new SquidVariable
                {
                    VariableSetId = sourceDto.VariableSetId,
                    Name = "DbPassword",
                    Value = sourceCiphertext,
                    IsSensitive = true,
                    Type = VariableType.String
                });
                await db.SaveChangesAsync();
                db.ChangeTracker.Clear();

                var copied = await service.CopyRunbookAsync(new CopyRunbookCommand
                {
                    SourceRunbookId = sourceDto.Id,
                    ProjectId = project.Id,
                    SpaceId = project.SpaceId
                });

                db.ChangeTracker.Clear();

                var copiedVariable = await db.Set<SquidVariable>().SingleAsync(v => v.VariableSetId == copied.VariableSetId);
                copiedVariable.IsSensitive.ShouldBeTrue();
                copiedVariable.Value.ShouldNotBeNullOrWhiteSpace();
                copiedVariable.Value.ShouldNotBe(plaintext);
                copiedVariable.Value.ShouldNotBe(sourceCiphertext);
                var targetContext = new EncryptionContext(EncryptionPurposes.Variable, copied.VariableSetId);
                encryption.Decrypt(copiedVariable.Value, targetContext).ShouldBe(plaintext);
                Should.Throw<InvalidOperationException>(() => encryption.Decrypt(copiedVariable.Value, sourceContext));
            }, extraRegistration: builder =>
            {
                builder.RegisterInstance(v3Encryption).As<IVariableEncryptionService>().SingleInstance();
            });
        });
    }

    [Fact]
    public async Task Delete_RemovesOnlyOwnedAggregateAndChildren()
    {
        var projectId = 0;
        var sourceId = 0;
        var sourceProcessId = 0;
        var sourceVariableSetId = 0;

        await Run<SquidDbContext>(async db =>
        {
            var project = await SeedProjectAsync(db);
            projectId = project.Id;
            var projectProcessId = project.DeploymentProcessId;
            var projectVariableSetId = project.VariableSetId;
            var otherProject = await SeedProjectAsync(db, "Other Project", "other-project");
            var otherId = 0;

            await Run<IRunbookService>(async service =>
            {
                var source = await service.CreateRunbookAsync(CreateCommand(project, "Delete Me"));
                sourceId = source.Id;
                sourceProcessId = source.ProcessId;
                sourceVariableSetId = source.VariableSetId;
                var other = await service.CreateRunbookAsync(CreateCommand(otherProject, "Keep Me"));
                otherId = other.Id;

                var sourceStep = await SeedStepAsync(db, source.ProcessId, 1, "Delete step");
                await SeedActionAsync(db, sourceStep.Id, 1, "Delete action");
                await SeedRunbookVariablesAsync(db, source.VariableSetId);
                var otherStep = await SeedStepAsync(db, other.ProcessId, 1, "Keep step");
                await SeedActionAsync(db, otherStep.Id, 1, "Keep action");
                db.ChangeTracker.Clear();

                var deleted = await service.DeleteRunbookAsync(new DeleteRunbookCommand
                {
                    Id = source.Id,
                    ProjectId = project.Id,
                    SpaceId = project.SpaceId
                });

                deleted.Id.ShouldBe(source.Id);
            });

            db.ChangeTracker.Clear();
            (await db.Set<Runbook>().AnyAsync(r => r.Id == sourceId)).ShouldBeFalse();
            (await db.Set<Runbook>().AnyAsync(r => r.Id == otherId)).ShouldBeTrue();
            (await db.Set<DeploymentProcess>().AnyAsync(p => p.Id == projectProcessId)).ShouldBeTrue();
            (await db.Set<VariableSet>().AnyAsync(v => v.Id == projectVariableSetId)).ShouldBeTrue();
            (await db.Set<DeploymentProcess>().AnyAsync(p => p.Id == sourceProcessId)).ShouldBeFalse();
            (await db.Set<VariableSet>().AnyAsync(v => v.Id == sourceVariableSetId)).ShouldBeFalse();
            (await db.Set<DeploymentStep>().AnyAsync(s => s.Name == "Keep step")).ShouldBeTrue();
            (await db.Set<DeploymentStep>().AnyAsync(s => s.Name == "Delete step")).ShouldBeFalse();
            (await db.Set<DeploymentAction>().AnyAsync(a => a.Name == "Keep action")).ShouldBeTrue();
            (await db.Set<DeploymentAction>().AnyAsync(a => a.Name == "Delete action")).ShouldBeFalse();
            (await db.Set<Squid.Core.Persistence.Entities.Deployments.Variable>()
                .AnyAsync(v => v.Name == "Delete Variable")).ShouldBeFalse();
            (await db.Set<VariableScope>().AnyAsync(s => s.ScopeValue == "delete-scope")).ShouldBeFalse();
        });

        await Run<SquidDbContext>(async db =>
        {
            var deletedEvents = (await db.Set<Squid.Core.Persistence.Entities.Events.Event>()
                    .OrderByDescending(e => e.Id)
                    .ToListAsync())
                .Where(e =>
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(e.ReferencesJson);
                    return doc.RootElement.TryGetProperty("DocumentType", out var documentType)
                           && documentType.GetString() == "Runbook";
                })
                .ToList();

            deletedEvents.Count(e => e.Category == EventCategory.DocumentDeleted).ShouldBeGreaterThanOrEqualTo(1);
            var deletedEvent = deletedEvents.First(e => e.Category == EventCategory.DocumentDeleted);
            deletedEvent.ProjectId.ShouldBe(projectId);
            AssertDocumentReference(deletedEvent.ReferencesJson, "Runbook", sourceId, "Delete Me");
        });
    }

    [Fact]
    public async Task Publish_CreatesImmutableVersionsAndReturnsCurrentVersion()
    {
        await Run<SquidDbContext>(async db =>
        {
            var project = await SeedProjectAsync(db);
            int runbookId = 0;
            int processId = 0;
            int actionId = 0;

            await Run<IRunbookService>(async service =>
            {
                var created = await service.CreateRunbookAsync(CreateCommand(project, "Publishable Runbook"));
                runbookId = created.Id;
                processId = created.ProcessId;
            });

            var step = await SeedStepAsync(db, processId, 1, "Publish script");
            var action = await SeedActionAsync(db, step.Id, 1, "Run script");
            actionId = action.Id;
            await AddInlineBashScriptAsync(db, action.Id, "echo version-a");

            var first = await Run<IRunbookService, RunbookPublishedSnapshotDto>(service =>
                service.PublishRunbookAsync(PublishCommand(runbookId, project)));
            first.Version.ShouldBe(1);

            var actionBody = await db.Set<DeploymentActionProperty>()
                .SingleAsync(p => p.ActionId == actionId && p.PropertyName == "Squid.Action.Script.ScriptBody");
            actionBody.PropertyValue = "echo version-b";
            await db.SaveChangesAsync();

            var second = await Run<IRunbookService, RunbookPublishedSnapshotDto>(service =>
                service.PublishRunbookAsync(PublishCommand(runbookId, project)));
            second.Version.ShouldBe(2);
            second.Id.ShouldNotBe(first.Id);

            db.ChangeTracker.Clear();
            var snapshots = await db.Set<RunbookSnapshot>()
                .AsNoTracking()
                .Where(s => s.RunbookId == runbookId)
                .OrderBy(s => s.Version)
                .ToListAsync();
            snapshots.Count.ShouldBe(2);
            snapshots[0].Version.ShouldBe(1);
            snapshots[0].CompressionType.ShouldBe("GZIP");
            snapshots[0].ContentHash.ShouldNotBeNullOrWhiteSpace();
            snapshots[0].UncompressedSize.ShouldBeGreaterThan(0);
            snapshots[1].Version.ShouldBe(2);

            var oldSnapshot = UtilService.DecompressFromGzip<DeploymentProcessSnapshotDataDto>(snapshots[0].SnapshotData);
            var newSnapshot = UtilService.DecompressFromGzip<DeploymentProcessSnapshotDataDto>(snapshots[1].SnapshotData);
            oldSnapshot.StepSnapshots.Single().ActionSnapshots.Single().Properties["Squid.Action.Script.ScriptBody"]
                .ShouldBe("echo version-a");
            newSnapshot.StepSnapshots.Single().ActionSnapshots.Single().Properties["Squid.Action.Script.ScriptBody"]
                .ShouldBe("echo version-b");
            snapshots[0].ContentHash.ShouldBe(UtilService.BuildSnapshotBlob(oldSnapshot).ContentHash);

            await Run<IRunbookService>(async service =>
            {
                var detail = await service.GetRunbookAsync(new GetRunbookRequest
                {
                    Id = runbookId,
                    ProjectId = project.Id,
                    SpaceId = project.SpaceId
                });
                detail.PublishedSnapshotId.ShouldBe(second.Id);
                detail.PublishedSnapshot.Version.ShouldBe(2);
            });

            db.ChangeTracker.Clear();
            (await db.Set<Runbook>().AnyAsync(r => r.Id == runbookId)).ShouldBeTrue();
            (await db.Set<RunbookSnapshot>().CountAsync(s => s.RunbookId == runbookId)).ShouldBe(2);
        });
    }

    [Fact]
    public async Task Publish_FailureAfterSnapshotInsertRollsBackSnapshotAndPointer()
    {
        await Run<SquidDbContext>(async db =>
        {
            var project = await SeedProjectAsync(db);
            var runbook = await Run<IRunbookService, RunbookDto>(async service =>
                await service.CreateRunbookAsync(CreateCommand(project, "Rollback publication")));
            var step = await SeedStepAsync(db, runbook.ProcessId, 1, "Publish script");
            var action = await SeedActionAsync(db, step.Id, 1, "Run script");
            await AddInlineBashScriptAsync(db, action.Id, "echo rollback");

            await Run<IRunbookService>(async service =>
            {
                await Should.ThrowAsync<InvalidOperationException>(() => service.PublishRunbookAsync(
                    PublishCommand(runbook.Id, project)));
            }, builder => builder.RegisterInstance(new FailPublicationAfterSnapshotSaveObserver())
                .As<IRunbookPublicationWriteObserver>());

            db.ChangeTracker.Clear();
            var persisted = await db.Set<Runbook>().SingleAsync(r => r.Id == runbook.Id);
            persisted.PublishedSnapshotId.ShouldBeNull();
            (await db.Set<RunbookSnapshot>().AnyAsync(s => s.RunbookId == runbook.Id)).ShouldBeFalse();
        });
    }

    [Fact]
    public async Task Publish_ConcurrentRequestsCommitOneVersionAndReturnConflict()
    {
        await Run<SquidDbContext>(async db =>
        {
            var project = await SeedProjectAsync(db);
            var runbook = await Run<IRunbookService, RunbookDto>(service =>
                service.CreateRunbookAsync(CreateCommand(project, "Concurrent publication")));
            var step = await SeedStepAsync(db, runbook.ProcessId, 1, "Publish script");
            var action = await SeedActionAsync(db, step.Id, 1, "Run script");
            await AddInlineBashScriptAsync(db, action.Id, "echo concurrent");

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var observer = new PausePublicationAfterSnapshotSaveObserver();
            var first = Run<IRunbookService, RunbookPublishedSnapshotDto>(service =>
                service.PublishRunbookAsync(PublishCommand(runbook.Id, project), timeout.Token),
                builder => builder.RegisterInstance(observer).As<IRunbookPublicationWriteObserver>());
            var secondBackend = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = Run<IRunbookService, SquidDbContext>(async (service, secondDb) =>
            {
                await observer.SnapshotSaved.Task.WaitAsync(timeout.Token);
                await secondDb.Database.OpenConnectionAsync(timeout.Token);
                secondBackend.SetResult(((NpgsqlConnection)secondDb.Database.GetDbConnection()).ProcessID);
                var conflict = await Should.ThrowAsync<RunbookConflictException>(() =>
                    service.PublishRunbookAsync(PublishCommand(runbook.Id, project), timeout.Token));
                conflict.Code.ShouldBe("runbook.publish_conflict");
            });

            try
            {
                var pid = await secondBackend.Task.WaitAsync(timeout.Token);
                // Release the first publisher only after the second has reached the competing write.
                while (!await db.Database.SqlQuery<bool>($"""SELECT cardinality(pg_blocking_pids({pid})) > 0 AS "Value" """)
                           .SingleAsync(timeout.Token))
                {
                    await Task.Delay(25, timeout.Token);
                }
            }
            finally
            {
                observer.Continue.TrySetResult();
                await Task.WhenAll(first, second);
            }

            var published = await first;
            published.Version.ShouldBe(1);
            var snapshots = await db.Set<RunbookSnapshot>().Where(s => s.RunbookId == runbook.Id).ToListAsync();
            snapshots.Single().Id.ShouldBe(published.Id);
            var persisted = await db.Set<Runbook>().AsNoTracking().SingleAsync(r => r.Id == runbook.Id);
            persisted.PublishedSnapshotId.ShouldBe(published.Id);
        });
    }

    [Fact]
    public async Task PublicationPersistence_LeavesDraftsUnpublishedAndEnforcesSnapshotOwnershipAndImmutability()
    {
        await Run<SquidDbContext>(async db =>
        {
            var project = await SeedProjectAsync(db);
            RunbookDto first = null;
            RunbookDto second = null;
            await Run<IRunbookService>(async service =>
            {
                first = await service.CreateRunbookAsync(CreateCommand(project, "Unpublished Draft"));
                second = await service.CreateRunbookAsync(CreateCommand(project, "Other Draft"));
            });

            db.ChangeTracker.Clear();
            (await db.Set<Runbook>().SingleAsync(r => r.Id == first.Id)).PublishedSnapshotId.ShouldBeNull();
            var firstSnapshot = new RunbookSnapshot
            {
                RunbookId = first.Id,
                Version = 1,
                PublishedAt = DateTimeOffset.UtcNow,
                PublishedBy = 1,
                SnapshotData = [1, 2, 3],
                ContentHash = new string('a', 64),
                CompressionType = "GZIP",
                UncompressedSize = 10
            };
            var otherSnapshot = new RunbookSnapshot
            {
                RunbookId = second.Id,
                Version = 1,
                PublishedAt = DateTimeOffset.UtcNow,
                PublishedBy = 1,
                SnapshotData = [4, 5, 6],
                ContentHash = new string('b', 64),
                CompressionType = "GZIP",
                UncompressedSize = 10
            };
            db.Set<RunbookSnapshot>().AddRange(firstSnapshot, otherSnapshot);
            await db.SaveChangesAsync();

            var versionViolation = await Should.ThrowAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO runbook_snapshot
                    (runbook_id, version, published_at, published_by, snapshot_data, content_hash, compression_type, uncompressed_size)
                VALUES
                    ({first.Id}, 1, {DateTimeOffset.UtcNow}, 1, {new byte[] { 7, 8, 9 }}, {new string('c', 64)}, 'GZIP', 10)
                """));
            versionViolation.ConstraintName.ShouldBe("uq_runbook_snapshot_version");

            var ownershipViolation = await Should.ThrowAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE runbook SET published_snapshot_id = {otherSnapshot.Id} WHERE id = {first.Id}"));
            ownershipViolation.ConstraintName.ShouldBe("fk_runbook_published_snapshot");

            var immutableViolation = await Should.ThrowAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE runbook_snapshot SET snapshot_data = {new byte[] { 9, 9, 9 }} WHERE id = {firstSnapshot.Id}"));
            immutableViolation.SqlState.ShouldBe("55000");
        });
    }

    [Theory]
    [InlineData("Squid.Action.Script.ExecutionLocation", "WorkerPool")]
    [InlineData("Squid.Action.Script.ExecutionLocation", "WorkerPoolForRoles")]
    [InlineData("Squid.Action.Script.ScriptSource", "GitRepository")]
    public async Task Publish_RejectsUnsupportedDraftWithoutCreatingSnapshot(string propertyName, string propertyValue)
    {
        await Run<SquidDbContext>(async db =>
        {
            var project = await SeedProjectAsync(db);
            var runbook = await Run<IRunbookService, RunbookDto>(async service =>
                await service.CreateRunbookAsync(CreateCommand(project, "Unsupported draft")));
            var step = await SeedStepAsync(db, runbook.ProcessId, 1, "No executable action");
            var action = await SeedActionAsync(db, step.Id, 1, "Unsupported action");
            await AddInlineBashScriptAsync(db, action.Id, "echo unsupported");
            var property = await db.Set<DeploymentActionProperty>()
                .SingleOrDefaultAsync(p => p.ActionId == action.Id && p.PropertyName == propertyName);
            if (property == null)
                db.Add(new DeploymentActionProperty { ActionId = action.Id, PropertyName = propertyName, PropertyValue = propertyValue });
            else
                property.PropertyValue = propertyValue;
            await db.SaveChangesAsync();

            await Run<IRunbookService>(async service =>
            {
                var error = await Should.ThrowAsync<RunbookValidationException>(() =>
                    service.PublishRunbookAsync(PublishCommand(runbook.Id, project)));
                error.Code.ShouldBe("runbook.unsupported_draft");
            });

            db.ChangeTracker.Clear();
            (await db.Set<Runbook>().SingleAsync(r => r.Id == runbook.Id)).PublishedSnapshotId.ShouldBeNull();
            (await db.Set<RunbookSnapshot>().AnyAsync(s => s.RunbookId == runbook.Id)).ShouldBeFalse();
        });
    }

    [Fact]
    public async Task List_IsBoundedAndProjectScoped()
    {
        await Run<SquidDbContext>(async db =>
        {
            var project = await SeedProjectAsync(db);
            var otherProject = await SeedProjectAsync(db, "Other Project", "other-project");

            await Run<IRunbookService>(async service =>
            {
                await service.CreateRunbookAsync(CreateCommand(project, "Runbook A"));
                await service.CreateRunbookAsync(CreateCommand(project, "Runbook B"));
                await service.CreateRunbookAsync(CreateCommand(otherProject, "Runbook C"));

                var page = await service.GetRunbooksAsync(new GetRunbooksRequest
                {
                    ProjectId = project.Id,
                    SpaceId = project.SpaceId,
                    PageIndex = 1,
                    PageSize = 1
                });

                page.Count.ShouldBe(2);
                page.Runbooks.Count.ShouldBe(1);
                page.Runbooks[0].ProjectId.ShouldBe(project.Id);
            });
        });
    }

    private static CreateRunbookCommand CreateCommand(
        SquidProject project,
        string name,
        string description = null,
        params string[] tags)
    {
        return new CreateRunbookCommand
        {
            Runbook = new CreateRunbookModel
            {
                ProjectId = project.Id,
                SpaceId = project.SpaceId,
                Name = name,
                Description = description,
                Tags = tags.ToList()
            }
        };
    }

    private static PublishRunbookCommand PublishCommand(int runbookId, SquidProject project) => new()
    {
        Id = runbookId,
        ProjectId = project.Id,
        SpaceId = project.SpaceId
    };

    private static async Task AddInlineBashScriptAsync(SquidDbContext db, int actionId, string body)
    {
        var action = await db.Set<DeploymentAction>().SingleAsync(a => a.Id == actionId);
        action.ActionType = "Squid.Script";
        db.Set<DeploymentActionProperty>().AddRange(
            new DeploymentActionProperty
            {
                ActionId = actionId,
                PropertyName = "Squid.Action.Script.ScriptSource",
                PropertyValue = "Inline"
            },
            new DeploymentActionProperty
            {
                ActionId = actionId,
                PropertyName = "Squid.Action.Script.Syntax",
                PropertyValue = "Bash"
            },
            new DeploymentActionProperty
            {
                ActionId = actionId,
                PropertyName = "Squid.Action.Script.ScriptBody",
                PropertyValue = body
            });
        await db.SaveChangesAsync();
    }

    private static void AssertDocumentReference(
        string referencesJson,
        string documentType,
        int documentId,
        string name)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(referencesJson);
        var root = doc.RootElement;

        root.GetProperty("DocumentType").GetString().ShouldBe(documentType);
        root.GetProperty("DocumentId").GetInt32().ShouldBe(documentId);
        root.GetProperty("Name").GetString().ShouldBe(name);
    }

    private static async Task<SquidProject> SeedProjectAsync(
        SquidDbContext db,
        string name = "Runbook Project",
        string slug = "runbook-project",
        int spaceId = 1)
    {
        var process = new DeploymentProcess
        {
            SpaceId = spaceId,
            ProcessKind = DeploymentProcessKind.ProjectDeployment,
            OwnerId = null
        };
        db.Set<DeploymentProcess>().Add(process);
        await db.SaveChangesAsync();

        var variableSet = new VariableSet
        {
            Name = name,
            OwnerType = VariableSetOwnerType.Project,
            OwnerId = 0,
            SpaceId = spaceId,
            RelatedDocumentIds = "[]"
        };
        db.Set<VariableSet>().Add(variableSet);
        await db.SaveChangesAsync();

        var project = new SquidProject
        {
            Name = name,
            Slug = slug,
            DeploymentProcessId = process.Id,
            VariableSetId = variableSet.Id,
            ProjectGroupId = 1,
            LifecycleId = 1,
            AutoCreateRelease = false,
            Json = string.Empty,
            IncludedLibraryVariableSetIds = "[]",
            SpaceId = spaceId
        };
        db.Set<SquidProject>().Add(project);
        await db.SaveChangesAsync();

        process.ProjectId = project.Id;
        variableSet.OwnerId = project.Id;
        await db.SaveChangesAsync();
        return project;
    }

    private static async Task<DeploymentStep> SeedStepAsync(
        SquidDbContext db,
        int processId,
        int order,
        string name)
    {
        var step = new DeploymentStep
        {
            ProcessId = processId,
            StepOrder = order,
            Name = name,
            StepType = "Action",
            Condition = "Success",
            StartTrigger = string.Empty,
            PackageRequirement = string.Empty
        };
        db.Set<DeploymentStep>().Add(step);
        await db.SaveChangesAsync();
        return step;
    }

    private static async Task<DeploymentAction> SeedActionAsync(
        SquidDbContext db,
        int stepId,
        int order,
        string name)
    {
        var action = new DeploymentAction
        {
            StepId = stepId,
            ActionOrder = order,
            Name = name,
            ActionType = "Octopus.Script",
            IsDisabled = false,
            IsRequired = true
        };
        db.Set<DeploymentAction>().Add(action);
        await db.SaveChangesAsync();
        return action;
    }

    private static async Task SeedActionChildRowsAsync(SquidDbContext db, int actionId)
    {
        db.Set<DeploymentActionProperty>().Add(new DeploymentActionProperty
        {
            ActionId = actionId,
            PropertyName = "Octopus.Action.Script.ScriptBody",
            PropertyValue = "Write-Host 'hello'"
        });
        db.Set<ActionEnvironment>().Add(new ActionEnvironment
        {
            ActionId = actionId,
            EnvironmentId = 1
        });
        db.Set<ActionExcludedEnvironment>().Add(new ActionExcludedEnvironment
        {
            ActionId = actionId,
            EnvironmentId = 2
        });
        db.Set<ActionChannel>().Add(new ActionChannel
        {
            ActionId = actionId,
            ChannelId = 1
        });
        db.Set<ActionMachineRole>().Add(new ActionMachineRole
        {
            ActionId = actionId,
            MachineRole = "web"
        });
        await db.SaveChangesAsync();
    }

    private static async Task AddStepWithChildrenAsync(SquidDbContext db, int processId)
    {
        var step = await SeedStepAsync(db, processId, 2, "Second");
        db.Set<DeploymentStepProperty>().Add(new DeploymentStepProperty
        {
            StepId = step.Id,
            PropertyName = "StepProperty",
            PropertyValue = "StepValue"
        });
        var action = await SeedActionAsync(db, step.Id, 1, "Second Script");
        await SeedActionChildRowsAsync(db, action.Id);
    }

    private static async Task SeedRunbookVariablesAsync(SquidDbContext db, int variableSetId)
    {
        var variable = new Squid.Core.Persistence.Entities.Deployments.Variable
        {
            VariableSetId = variableSetId,
            Name = "Delete Variable",
            Value = "delete-me",
            Type = Squid.Message.Enums.VariableType.String,
            SortOrder = 1
        };
        db.Set<Squid.Core.Persistence.Entities.Deployments.Variable>().Add(variable);
        await db.SaveChangesAsync();

        db.Set<VariableScope>().Add(new VariableScope
        {
            VariableId = variable.Id,
            ScopeType = Squid.Message.Enums.VariableScopeType.Environment,
            ScopeValue = "delete-scope"
        });
        await db.SaveChangesAsync();
    }
}

internal sealed class FailPublicationAfterSnapshotSaveObserver : IRunbookPublicationWriteObserver
{
    public Task AfterSnapshotSavedBeforePointerUpdateAsync(
        int runbookId, int snapshotId, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Injected failure after snapshot insertion.");
}

internal sealed class PausePublicationAfterSnapshotSaveObserver : IRunbookPublicationWriteObserver
{
    public TaskCompletionSource SnapshotSaved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task AfterSnapshotSavedBeforePointerUpdateAsync(
        int runbookId, int snapshotId, CancellationToken cancellationToken = default)
    {
        SnapshotSaved.SetResult();
        return Continue.Task.WaitAsync(cancellationToken);
    }
}
