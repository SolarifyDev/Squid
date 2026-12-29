using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.PackageStorage;
using Squid.Core.Services.Events;
using Environment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.UnitTests.Events;

public class AuditDocumentRegistryTests
{
    private readonly AuditDocumentRegistry _registry = new();

    [Fact]
    public void Project_MapsToProjectFeedKey_NameIsProjectName()
    {
        _registry.TryDescribe(new Project { Id = 5, SpaceId = 2, Name = "Checkout" }, out var type, out var keys).ShouldBeTrue();

        type.ShouldBe("Project");
        keys.SpaceId.ShouldBe(2);
        keys.ProjectId.ShouldBe(5);
        keys.ReleaseId.ShouldBeNull();
        keys.Name.ShouldBe("Checkout");
    }

    [Fact]
    public void Release_AlsoCarriesProjectId_SoItShowsOnTheProjectFeed_NameIsVersion()
    {
        _registry.TryDescribe(new Release { Id = 9, ProjectId = 5, SpaceId = 2, Version = "6.6.2" }, out var type, out var keys).ShouldBeTrue();

        type.ShouldBe("Release");
        keys.ReleaseId.ShouldBe(9);
        keys.ProjectId.ShouldBe(5);
        keys.Name.ShouldBe("6.6.2");
    }

    [Fact]
    public void ProjectTrigger_MapsToOwningProjectWithoutConfigurationContents()
    {
        var trigger = new ProjectTrigger { Id = 7, ProjectId = 5, SpaceId = 2, Name = "Nightly" };

        _registry.TryDescribe(trigger, out var type, out var keys).ShouldBeTrue();
        type.ShouldBe("ProjectTrigger");
        keys.SpaceId.ShouldBe(2);
        keys.ProjectId.ShouldBe(5);
        keys.Name.ShouldBe("Nightly");
    }

    [Fact]
    public void Machine_MapsToMachineFeedKey()
    {
        _registry.TryDescribe(new Machine { Id = 7, SpaceId = 2, Name = "web-01" }, out var type, out var keys).ShouldBeTrue();

        type.ShouldBe("Machine");
        keys.MachineId.ShouldBe(7);
        keys.Name.ShouldBe("web-01");
    }

    [Fact]
    public void Environment_MapsToEnvironmentFeedKey()
    {
        _registry.TryDescribe(new Environment { Id = 3, SpaceId = 2, Name = "Production" }, out var type, out var keys).ShouldBeTrue();

        type.ShouldBe("Environment");
        keys.EnvironmentId.ShouldBe(3);
        keys.Name.ShouldBe("Production");
    }

    [Fact]
    public void Runbook_MapsToRunbookDocumentWithProjectFeedKey()
    {
        _registry.TryDescribe(
            new Runbook { Id = 11, ProjectId = 5, SpaceId = 2, Name = "Payment Recovery" },
            out var type,
            out var keys).ShouldBeTrue();

        type.ShouldBe("Runbook");
        keys.SpaceId.ShouldBe(2);
        keys.ProjectId.ShouldBe(5);
        keys.DocumentId.ShouldBe(11);
        keys.Name.ShouldBe("Payment Recovery");
    }

    [Fact]
    public void RunbookOwnedVariableSet_IsNotAudited_PreventingCrossProjectNameLeak()
    {
        _registry.TryDescribe(
            new VariableSet { Id = 12, SpaceId = 2, Name = "Secret Runbook Name", OwnerType = Squid.Message.Enums.VariableSetOwnerType.Runbook, OwnerId = 5 },
            out var type,
            out var keys).ShouldBeFalse();
        type.ShouldBeNull();
        keys.ShouldBeNull();

        _registry.TryDescribe(
            new VariableSet { Id = 13, SpaceId = 2, Name = "Library Vars", OwnerType = Squid.Message.Enums.VariableSetOwnerType.LibraryVariableSet, OwnerId = 1 },
            out var libType,
            out _).ShouldBeTrue();
        libType.ShouldBe("VariableSet");
    }

    [Fact]
    public void UnregisteredEntity_IsNotAudited()
    {
        // The registry is a deliberate allowlist of user-facing documents — being IAuditable
        // or just any object must NOT make an entity part of the audit stream.
        _registry.TryDescribe(new object(), out var type, out var keys).ShouldBeFalse();
        type.ShouldBeNull();
        keys.ShouldBeNull();
    }

    [Fact]
    public void Null_IsNotAudited()
    {
        _registry.TryDescribe(null, out _, out _).ShouldBeFalse();
    }

    // One instance of every registered document type, each with its own id.
    private static readonly object[] EveryDocument =
    {
        new Project { Id = 101 }, new Release { Id = 102 }, new Environment { Id = 103 }, new Machine { Id = 104 }, new DeploymentAccount { Id = 105 },
        new Channel { Id = 106 }, new VariableSet { Id = 107 }, new ProjectGroup { Id = 108 }, new ExternalFeed { Id = 109 }, new Certificate { Id = 110 },
        new PackageStore { Id = 111 }, new ProjectTrigger { Id = 112 }, new Runbook { Id = 113 }
    };

    [Fact]
    public void EveryRegisteredDocument_CarriesItsOwnId_SoItsHistoryCanBeListedExactly()
    {
        var described = EveryDocument.Select(document => _registry.TryDescribe(document, out var type, out var keys) ? (Type: type, keys.DocumentId, Id: ((Squid.Core.Persistence.Entities.IEntity<int>)document).Id) : default).ToList();

        described.Select(d => d.Type).ShouldBe(AuditDocumentRegistry.RegisteredDocumentTypes, ignoreOrder: true);
        described.ShouldAllBe(d => d.DocumentId == d.Id);
    }

    [Fact]
    public void RegisteredDocumentTypes_CoverTheUserFacingDocumentSurface()
    {
        AuditDocumentRegistry.RegisteredDocumentTypes.ShouldBe(new[]
        {
            "Project", "Release", "Environment", "Machine", "DeploymentAccount",
            "Channel", "VariableSet", "ProjectGroup", "ExternalFeed", "Certificate", "ProjectTrigger", "PackageStore", "Runbook"
        }, ignoreOrder: true);
    }
}
