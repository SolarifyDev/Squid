using System.Linq;
using System.Text;
using System.Text.Json;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.OctopusImport.Octopus;

namespace Squid.UnitTests.Services.OctopusImport.Octopus;

public class OctopusResourceGraphBuilderTests
{
    private readonly OctopusInputExtractor _inputExtractor = new();
    private readonly OctopusManifestInventoryBuilder _inventoryBuilder = new();
    private readonly OctopusResourceGraphBuilder _graphBuilder = new();

    [Fact]
    public async Task Build_CurrentProjectConfiguration_CreatesTypedResourcesReferencesAndDependencies()
    {
        var projectGroupJson = """{"Id":"ProjectGroups-1","Name":"Default"}""";
        var environmentJson = """{"Id":"Environments-1","Name":"Production"}""";
        var lifecycleJson = """
                            {
                                "Id":"Lifecycles-1",
                                "Name":"Default",
                                "Phases":[
                                    {
                                        "Id":"Phase-1",
                                        "Name":"Deploy",
                                        "AutomaticDeploymentTargets":["Environments-1"]
                                    }
                                ]
                            }
                            """;
        var feedJson = """{"Id":"Feeds-1","Name":"Docker","FeedType":"Docker","FeedUri":"https://registry.example"}""";
        var channelJson = """{"Id":"Channels-1","Name":"Default","ProjectId":"Projects-1","LifecycleId":"Lifecycles-1","IsDefault":true}""";
        var settingsJson = """{"Id":"deploymentsettings-Projects-1","ProjectId":"Projects-1"}""";
        var variablesJson = """
                            {
                                "Id":"variableset-Projects-1",
                                "OwnerId":"Projects-1",
                                "OwnerType":"Project",
                                "Variables":[
                                    {
                                        "Id":"Variables-1",
                                        "Name":"Namespace",
                                        "Value":"#{Namespace}",
                                        "Scope":{
                                            "Environment":["Environments-1"],
                                            "Channel":["Channels-1"],
                                            "Action":["Actions-1"],
                                            "Role":["aws-eks-us"]
                                        }
                                    }
                                ]
                            }
                            """;
        var processJson = """
                          {
                              "Id":"deploymentprocess-Projects-1",
                              "OwnerId":"Projects-1",
                              "Steps":[
                                  {
                                      "Id":"Steps-1",
                                      "Name":"Deploy",
                                      "Actions":[
                                          {
                                              "Id":"Actions-1",
                                              "Name":"Deploy containers",
                                              "ActionType":"Octopus.KubernetesDeployContainers",
                                              "Environments":["Environments-1"],
                                              "Channels":["Channels-1"],
                                              "Container":{"FeedId":"Feeds-1"},
                                              "Packages":[{"Id":"Packages-1","FeedId":"Feeds-1"}],
                                              "Properties":{"Octopus.Action.TargetRoles":"aws-eks-us"}
                                          }
                                      ]
                                  }
                              ]
                          }
                          """;
        var projectJson = """
                          {
                              "Id":"Projects-1",
                              "Name":"Project",
                              "VariableSetId":"variableset-Projects-1",
                              "DeploymentProcessId":"deploymentprocess-Projects-1",
                              "DeploymentSettingsId":"deploymentsettings-Projects-1",
                              "ProjectGroupId":"ProjectGroups-1",
                              "LifecycleId":"Lifecycles-1"
                          }
                          """;

        var inventory = await BuildInventoryAsync(
            ("ProjectGroups-1", "ProjectGroup", "ProjectGroups-1.json", projectGroupJson),
            ("Environments-1", "StaticDeploymentEnvironment", "Environments-1.json", environmentJson),
            ("Lifecycles-1", "Lifecycle", "Lifecycles-1.json", lifecycleJson),
            ("Feeds-1", "DockerFeed", "Feeds-1.json", feedJson),
            ("Channels-1", "Channel", "Channels-1.json", channelJson),
            ("deploymentsettings-Projects-1", "DeploymentSettings", "deploymentsettings-Projects-1.json", settingsJson),
            ("variableset-Projects-1", "ProjectVariables", "variableset-Projects-1.json", variablesJson),
            ("deploymentprocess-Projects-1", "DeploymentProcess", "deploymentprocess-Projects-1.json", processJson),
            ("Projects-1", "Project", "Projects-1.json", projectJson));

        var graph = _graphBuilder.Build(inventory);

        graph.Diagnostics.ShouldBeEmpty();
        graph.Resources.Single(r => r.SourceId == "Projects-1").Kind.ShouldBe(OctopusResourceKind.Project);
        graph.Resources.Single(r => r.SourceId == "deploymentprocess-Projects-1").OwnerProjectId.ShouldBe("Projects-1");
        graph.Resources.Single(r => r.SourceId == "Projects-1/step/Steps-1").ParentSourceId.ShouldBe("deploymentprocess-Projects-1");
        graph.Resources.Single(r => r.SourceId == "Projects-1/action/Actions-1").ParentSourceId.ShouldBe("Projects-1/step/Steps-1");
        graph.Resources.Single(r => r.SourceId == "Projects-1/variable/Variables-1").ParentSourceId.ShouldBe("variableset-Projects-1");

        graph.References.ShouldContain(r =>
            r.FromSourceId == "Projects-1" &&
            r.ReferenceKind == OctopusResourceReferenceKind.ProjectGroup &&
            r.ToSourceId == "ProjectGroups-1");
        graph.References.ShouldContain(r =>
            r.FromSourceId == "Projects-1/action/Actions-1" &&
            r.ReferenceKind == OctopusResourceReferenceKind.Feed &&
            r.ToSourceId == "Feeds-1");
        graph.References.ShouldContain(r =>
            r.FromSourceId == "Projects-1/variable/Variables-1" &&
            r.ReferenceKind == OctopusResourceReferenceKind.TargetRole &&
            r.ToSourceId == "aws-eks-us");
        graph.Dependencies.ShouldContain(d =>
            d.SourceId == "Projects-1/action/Actions-1" &&
            d.ReferenceKind == OctopusResourceReferenceKind.Feed &&
            d.DependsOnSourceId == "Feeds-1");
        graph.Dependencies.ShouldContain(d =>
            d.SourceId == "deploymentprocess-Projects-1" &&
            d.ReferenceKind == OctopusResourceReferenceKind.Project &&
            d.DependsOnSourceId == "Projects-1");
    }

    [Fact]
    public async Task Build_HistoricalDocuments_MarksDocumentResourcesHistoricalWithoutExpandingSnapshotChildren()
    {
        var snapshotVariablesJson = """
                                    {
                                        "Id":"variableset-Projects-1-s-1-ABC",
                                        "OwnerId":"Projects-1",
                                        "Variables":[{"Id":"Variables-1","Name":"Snapshot"}]
                                    }
                                    """;
        var snapshotProcessJson = """
                                  {
                                      "Id":"deploymentprocess-Projects-1-s-1-ABC",
                                      "OwnerId":"Projects-1",
                                      "Steps":[{"Id":"Steps-1","Actions":[{"Id":"Actions-1"}]}]
                                  }
                                  """;
        var releaseJson = """
                          {
                              "Id":"Releases-1",
                              "ProjectId":"Projects-1",
                              "ChannelId":"Channels-1",
                              "ProjectVariableSetSnapshotId":"variableset-Projects-1-s-1-ABC",
                              "ProjectDeploymentProcessSnapshotId":"deploymentprocess-Projects-1-s-1-ABC"
                          }
                          """;
        var deploymentJson = """{"Id":"Deployments-1","ProjectId":"Projects-1","EnvironmentId":"Environments-1","ReleaseId":"Releases-1","TaskId":"ServerTasks-1"}""";
        var taskJson = """{"Id":"ServerTasks-1","ProjectId":"Projects-1","EnvironmentId":"Environments-1"}""";

        var inventory = await BuildInventoryAsync(
            ("variableset-Projects-1-s-1-ABC", "ProjectVariables", "variableset-Projects-1-s-1-ABC.json", snapshotVariablesJson),
            ("deploymentprocess-Projects-1-s-1-ABC", "DeploymentProcess", "deploymentprocess-Projects-1-s-1-ABC.json", snapshotProcessJson),
            ("Releases-1", "Release", "Releases-1.json", releaseJson),
            ("Deployments-1", "Deployment", "Deployments-1.json", deploymentJson),
            ("ServerTasks-1", "ServerTask", "ServerTasks-1.json", taskJson));

        var graph = _graphBuilder.Build(inventory);

        graph.Resources.Single(r => r.SourceId == "variableset-Projects-1-s-1-ABC").IsHistorical.ShouldBeTrue();
        graph.Resources.Single(r => r.SourceId == "deploymentprocess-Projects-1-s-1-ABC").IsHistorical.ShouldBeTrue();
        graph.Resources.ShouldNotContain(r => r.SourceId == "Projects-1/variable/Variables-1");
        graph.Resources.ShouldNotContain(r => r.SourceId == "Projects-1/step/Steps-1");
        graph.Resources.ShouldNotContain(r => r.SourceId == "Projects-1/action/Actions-1");
        graph.Resources.Single(r => r.SourceId == "Releases-1").IsHistorical.ShouldBeFalse();
        graph.Resources.Single(r => r.SourceId == "Deployments-1").IsHistorical.ShouldBeFalse();
        graph.Resources.Single(r => r.SourceId == "ServerTasks-1").IsHistorical.ShouldBeFalse();
        graph.References.ShouldContain(r =>
            r.FromSourceId == "Releases-1" &&
            r.ReferenceKind == OctopusResourceReferenceKind.VariableSetSnapshot &&
            r.ToSourceId == "variableset-Projects-1-s-1-ABC");
        graph.References.Single(r =>
            r.FromSourceId == "Releases-1" &&
            r.ReferenceKind == OctopusResourceReferenceKind.VariableSetSnapshot)
            .IsRequired.ShouldBeFalse();
        graph.References.Single(r =>
            r.FromSourceId == "Releases-1" &&
            r.ReferenceKind == OctopusResourceReferenceKind.DeploymentProcessSnapshot)
            .CreatesDependency.ShouldBeFalse();
    }

    [Fact]
    public async Task Build_DuplicateChildIdsAcrossHistoricalSnapshots_DoesNotBlockExtraction()
    {
        const string firstSnapshotJson = """
                                         {
                                             "Id":"variableset-Projects-1-s-1-ABC",
                                             "OwnerId":"Projects-1",
                                             "Variables":[{"Id":"Variables-Reused","Name":"Snapshot variable"}]
                                         }
                                         """;
        const string secondSnapshotJson = """
                                          {
                                              "Id":"variableset-Projects-1-s-2-DEF",
                                              "OwnerId":"Projects-1",
                                              "Variables":[{"Id":"Variables-Reused","Name":"Snapshot variable"}]
                                          }
                                          """;
        const string firstProcessSnapshotJson = """
                                                {
                                                    "Id":"deploymentprocess-Projects-1-s-1-ABC",
                                                    "OwnerId":"Projects-1",
                                                    "Steps":[{"Id":"Steps-Reused","Actions":[{"Id":"Actions-Reused"}]}]
                                                }
                                                """;
        const string secondProcessSnapshotJson = """
                                                 {
                                                     "Id":"deploymentprocess-Projects-1-s-2-DEF",
                                                     "OwnerId":"Projects-1",
                                                     "Steps":[{"Id":"Steps-Reused","Actions":[{"Id":"Actions-Reused"}]}]
                                                 }
                                                 """;

        var inventory = await BuildInventoryAsync(
            ("variableset-Projects-1-s-1-ABC", "ProjectVariables", "variableset-Projects-1-s-1-ABC.json", firstSnapshotJson),
            ("variableset-Projects-1-s-2-DEF", "ProjectVariables", "variableset-Projects-1-s-2-DEF.json", secondSnapshotJson),
            ("deploymentprocess-Projects-1-s-1-ABC", "DeploymentProcess", "deploymentprocess-Projects-1-s-1-ABC.json", firstProcessSnapshotJson),
            ("deploymentprocess-Projects-1-s-2-DEF", "DeploymentProcess", "deploymentprocess-Projects-1-s-2-DEF.json", secondProcessSnapshotJson));

        var graph = _graphBuilder.Build(inventory);

        graph.Diagnostics.ShouldNotContain(d => d.Code == OctopusInputExtractionDiagnosticCodes.GraphDuplicateSourceId);
        graph.Resources.Count(r => r.Kind == OctopusResourceKind.VariableSetSnapshot).ShouldBe(2);
        graph.Resources.Count(r => r.Kind == OctopusResourceKind.DeploymentProcessSnapshot).ShouldBe(2);
        graph.Resources.ShouldNotContain(r => r.SourceId == "Variables-Reused");
        graph.Resources.ShouldNotContain(r => r.SourceId == "Steps-Reused");
        graph.Resources.ShouldNotContain(r => r.SourceId == "Actions-Reused");
    }

    [Fact]
    public async Task Build_CurrentDocumentOverridesHistoricalDuplicateSourceIdWithoutBlocker()
    {
        const string historicalProcessJson = """
                                             {
                                                 "Id":"deploymentprocess-Projects-1",
                                                 "OwnerId":"Projects-1",
                                                 "Steps":[]
                                             }
                                             """;
        const string currentProcessJson = """
                                          {
                                              "Id":"deploymentprocess-Projects-1",
                                              "OwnerId":"Projects-1",
                                              "Steps":[
                                                  {
                                                      "Id":"Steps-1",
                                                      "Name":"Deploy",
                                                      "Actions":[]
                                                  }
                                              ]
                                          }
                                          """;

        var inventory = await BuildInventoryAsync(
            ("deploymentprocess-Projects-1-s-1-ABC", "DeploymentProcess", "deploymentprocess-Projects-1-s-1-ABC.json", historicalProcessJson),
            ("deploymentprocess-Projects-1", "DeploymentProcess", "deploymentprocess-Projects-1.json", currentProcessJson));

        var graph = _graphBuilder.Build(inventory);

        graph.Diagnostics.ShouldNotContain(d => d.Code == OctopusInputExtractionDiagnosticCodes.GraphDuplicateSourceId);
        graph.Resources.Count(r => r.SourceId == "deploymentprocess-Projects-1").ShouldBe(1);
        graph.Resources.Single(r => r.SourceId == "deploymentprocess-Projects-1").IsHistorical.ShouldBeFalse();
        graph.Resources.ShouldContain(r => r.SourceId == "Projects-1/step/Steps-1");
    }

    [Fact]
    public async Task Build_MalformedTypedDocument_AddsBlockerWithoutSourceValues()
    {
        var sourceValue = "source-value-that-must-not-leak";
        var malformedProjectJson = "{\"Id\":\"Projects-1\",\"Name\":\"" + sourceValue + "\",\"IncludedLibraryVariableSetIds\":{}}";
        var inventory = await BuildInventoryAsync(("Projects-1", "Project", "Projects-1.json", malformedProjectJson));

        var graph = _graphBuilder.Build(inventory);

        var diagnostic = graph.Diagnostics.Single(d => d.Code == OctopusInputExtractionDiagnosticCodes.GraphDocumentMalformed);
        diagnostic.SourcePath.ShouldBe("Projects-1.json");
        diagnostic.SourceId.ShouldBe("Projects-1");
        diagnostic.Message.ShouldNotContain(sourceValue);
        graph.HasBlockers.ShouldBeTrue();
    }

    [Fact]
    public async Task Build_DuplicateNestedSourceId_AddsBlocker()
    {
        var processJson = """
                          {
                              "Id":"deploymentprocess-Projects-1",
                              "OwnerId":"Projects-1",
                              "Steps":[
                                  {"Id":"Steps-1","Actions":[{"Id":"Actions-1"}]},
                                  {"Id":"Steps-1","Actions":[{"Id":"Actions-2"}]}
                              ]
                          }
                          """;
        var inventory = await BuildInventoryAsync(("deploymentprocess-Projects-1", "DeploymentProcess", "deploymentprocess-Projects-1.json", processJson));

        var graph = _graphBuilder.Build(inventory);

        var diagnostic = graph.Diagnostics.Single(d => d.Code == OctopusInputExtractionDiagnosticCodes.GraphDuplicateSourceId);
        diagnostic.SourceId.ShouldBe("Projects-1/step/Steps-1");
        diagnostic.SourcePath.ShouldBe("deploymentprocess-Projects-1.json");
        graph.HasBlockers.ShouldBeTrue();
    }

    [Fact]
    public async Task Build_MissingReferenceTarget_KeepsTypedReferenceWithoutBlocker()
    {
        var projectJson = """{"Id":"Projects-1","Name":"Project","LifecycleId":"Lifecycles-Missing"}""";
        var inventory = await BuildInventoryAsync(("Projects-1", "Project", "Projects-1.json", projectJson));

        var graph = _graphBuilder.Build(inventory);

        graph.Diagnostics.ShouldBeEmpty();
        graph.References.Single(r => r.ReferenceKind == OctopusResourceReferenceKind.Lifecycle).ToSourceId.ShouldBe("Lifecycles-Missing");
    }

    [Fact]
    public async Task Build_WorkerPoolDocument_AddsWorkerPoolResourceWithoutBlocker()
    {
        var workerPoolJson = """{"Id":"WorkerPools-1","Name":"Default Worker Pool","DocumentType":"WorkerPool"}""";
        var inventory = await BuildInventoryAsync(("WorkerPools-1", "WorkerPool", "WorkerPools-1.json", workerPoolJson));

        var graph = _graphBuilder.Build(inventory);

        graph.Diagnostics.ShouldNotContain(d => d.Severity == Squid.Message.Enums.OctopusImport.OctopusImportCompatibilitySeverity.Blocker);
        var resource = graph.Resources.Single();
        resource.SourceId.ShouldBe("WorkerPools-1");
        resource.Kind.ShouldBe(OctopusResourceKind.WorkerPool);
        resource.DocumentKind.ShouldBe(OctopusDocumentKind.WorkerPool);
    }

    [Fact]
    public async Task Build_LibraryVariableSetExport_LinksProjectLibraryAndOwnedVariablesWithoutProjectOwnership()
    {
        var libraryJson = """{"Id":"LibraryVariableSets-1","Name":"Shared","VariableSetId":"variableset-LibraryVariableSets-1","ContentType":"Variables"}""";
        var libraryVariablesJson = """
                                   {
                                       "Id":"variableset-LibraryVariableSets-1",
                                       "OwnerId":"LibraryVariableSets-1",
                                       "OwnerType":"LibraryVariableSet",
                                       "Variables":[{"Id":"lib-var-1","Name":"Shared:Url","Value":"https://x","Scope":{"Environment":["Environments-1"]}}]
                                   }
                                   """;
        var projectJson = """{"Id":"Projects-1","Name":"App","ProjectGroupId":"ProjectGroups-1","LifecycleId":"Lifecycles-1","IncludedLibraryVariableSetIds":["LibraryVariableSets-1"]}""";

        var inventory = await BuildInventoryAsync(
            ("LibraryVariableSets-1", "LibraryVariableSet", "LibraryVariableSets-1.json", libraryJson),
            ("variableset-LibraryVariableSets-1", "LibraryVariables", "variableset-LibraryVariableSets-1.json", libraryVariablesJson),
            ("Projects-1", "Project", "Projects-1.json", projectJson));

        var graph = _graphBuilder.Build(inventory);

        graph.Diagnostics.ShouldNotContain(d => d.Severity == Squid.Message.Enums.OctopusImport.OctopusImportCompatibilitySeverity.Blocker);
        var library = graph.Resources.Single(r => r.SourceId == "LibraryVariableSets-1");
        library.Kind.ShouldBe(OctopusResourceKind.LibraryVariableSet);
        library.GetSource<OctopusLibraryVariableSetDto>().VariableSetId.ShouldBe("variableset-LibraryVariableSets-1");

        var variableSet = graph.Resources.Single(r => r.SourceId == "variableset-LibraryVariableSets-1");
        variableSet.Kind.ShouldBe(OctopusResourceKind.VariableSet);
        variableSet.OwnerProjectId.ShouldBeNull();
        variableSet.ParentSourceId.ShouldBe("LibraryVariableSets-1");
        graph.Resources.Single(r => r.SourceId == "LibraryVariableSets-1/variable/lib-var-1").OwnerProjectId.ShouldBeNull();

        graph.Dependencies.ShouldContain(new OctopusResourceDependency("Projects-1", "LibraryVariableSets-1", OctopusResourceReferenceKind.LibraryVariableSet, OctopusResourceKind.LibraryVariableSet));
        graph.Dependencies.ShouldContain(new OctopusResourceDependency("variableset-LibraryVariableSets-1", "LibraryVariableSets-1", OctopusResourceReferenceKind.LibraryVariableSet, OctopusResourceKind.LibraryVariableSet));
        graph.Dependencies.ShouldNotContain(d => d.SourceId == "LibraryVariableSets-1");
    }

    [Fact]
    public async Task Build_ActionTemplate_IsTypedAndAMalformedTemplateFallsBackWithoutBlocking()
    {
        var templateJson = """{"Id":"ActionTemplates-1","Name":"Notify","ActionType":"Octopus.Script","Version":3,"Parameters":[{"Id":"p1","Name":"BotUrl","DefaultValue":"https://default","DisplaySettings":{"Octopus.ControlType":"SingleLineText"}}]}""";
        var malformedJson = """{"Id":"ActionTemplates-2","Name":"Odd","Version":"not-a-number","Parameters":{"unexpected":true}}""";

        var inventory = await BuildInventoryAsync(
            ("ActionTemplates-1", "ActionTemplate", "ActionTemplates-1.json", templateJson),
            ("ActionTemplates-2", "ActionTemplate", "ActionTemplates-2.json", malformedJson));

        var graph = _graphBuilder.Build(inventory);

        graph.Diagnostics.ShouldNotContain(d => d.Severity == Squid.Message.Enums.OctopusImport.OctopusImportCompatibilitySeverity.Blocker);
        var template = graph.Resources.Single(r => r.SourceId == "ActionTemplates-1").GetSource<OctopusActionTemplateDto>();
        template.Parameters.Single().PlainDefaultValue.ShouldBe("https://default");
        graph.Resources.Single(r => r.SourceId == "ActionTemplates-2").Kind.ShouldBe(OctopusResourceKind.ActionTemplate);
    }

    [Theory]
    [InlineData("StaticWorkerPool")]
    [InlineData("DynamicWorkerPool")]
    public async Task Build_WorkerPoolDocumentTypes_AreClassifiedAsWorkerPool(string documentType)
    {
        var inventory = await BuildInventoryAsync(("WorkerPools-1", documentType, "WorkerPools-1.json", """{"Id":"WorkerPools-1","Name":"Default Worker Pool"}"""));

        var graph = _graphBuilder.Build(inventory);

        graph.Resources.Single().Kind.ShouldBe(OctopusResourceKind.WorkerPool);
        graph.Diagnostics.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Teams-1", new[] { "Teams-1" })]
    [InlineData("Teams-1,Teams-2", new[] { "Teams-1", "Teams-2" })]
    [InlineData(" Teams-1 ; teams-everyone ", new[] { "Teams-1", "teams-everyone" })]
    public async Task Build_ManualActionResponsibleTeamIds_BecomeOptionalTeamReferencesFromTheAction(string responsibleTeamIds, string[] expectedTeamIds)
    {
        var processJson = JsonSerializer.Serialize(new
        {
            Id = "deploymentprocess-Projects-1",
            OwnerId = "Projects-1",
            Steps = new[] { new { Id = "Steps-1", Name = "Approve", Actions = new[] { new { Id = "Actions-1", Name = "Approve", ActionType = "Octopus.Manual", Properties = new Dictionary<string, string> { ["Octopus.Action.Manual.ResponsibleTeamIds"] = responsibleTeamIds } } } } }
        });

        var inventory = await BuildInventoryAsync(
            ("deploymentprocess-Projects-1", "DeploymentProcess", "deploymentprocess-Projects-1.json", processJson),
            ("Projects-1", "Project", "Projects-1.json", """{"Id":"Projects-1","Name":"Project","DeploymentProcessId":"deploymentprocess-Projects-1"}"""));

        var graph = _graphBuilder.Build(inventory);

        var teamReferences = graph.References.Where(r => r.ReferenceKind == OctopusResourceReferenceKind.Team).ToList();
        teamReferences.Select(r => r.ToSourceId).ShouldBe(expectedTeamIds, ignoreOrder: true);
        teamReferences.ShouldAllBe(r => r.FromSourceId == "Projects-1/action/Actions-1" && r.FromKind == OctopusResourceKind.DeploymentAction && r.ToKind == OctopusResourceKind.Team && !r.IsRequired);
    }

    [Fact]
    public async Task Build_ManualActionWithoutResponsibleTeams_HasNoTeamReferences()
    {
        var processJson = """{"Id":"deploymentprocess-Projects-1","OwnerId":"Projects-1","Steps":[{"Id":"Steps-1","Name":"Approve","Actions":[{"Id":"Actions-1","Name":"Approve","ActionType":"Octopus.Manual","Properties":{"Octopus.Action.Manual.Instructions":"ok"}}]}]}""";

        var inventory = await BuildInventoryAsync(("deploymentprocess-Projects-1", "DeploymentProcess", "deploymentprocess-Projects-1.json", processJson));

        var graph = _graphBuilder.Build(inventory);

        graph.References.ShouldNotContain(r => r.ReferenceKind == OctopusResourceReferenceKind.Team);
    }

    [Theory]
    [InlineData("teams-everyone", true, BuiltInTeamNames.Everyone)]
    [InlineData("TEAMS-ADMINISTRATORS", true, BuiltInTeamNames.Administrators)]
    [InlineData("teams-managers", false, null)]
    [InlineData("Teams-404", false, null)]
    public async Task BuiltInTeam_Synthesized_Theory(string teamId, bool expectSynthesized, string expectedName)
    {
        var graph = _graphBuilder.Build(await BuildInventoryAsync(ManualProcess(teamId)));

        var team = graph.Resources.SingleOrDefault(r => r.Kind == OctopusResourceKind.Team);

        if (!expectSynthesized)
        {
            team.ShouldBeNull(customMessage: "only built-in teams with a Squid equivalent are synthesized; the rest still fail closed in validation");
            return;
        }

        team.ShouldNotBeNull();
        team.SourceId.ShouldBe(teamId);
        team.Name.ShouldBe(expectedName);
        team.DocumentKind.ShouldBe(OctopusDocumentKind.Team);
        team.IsHistorical.ShouldBeFalse();
        team.SourcePath.ShouldBe($"builtin/{teamId}");
        team.GetSource<OctopusTeamDto>().Id.ShouldBe(teamId);
        graph.Diagnostics.ShouldBeEmpty();
    }

    [Fact]
    public async Task BuiltInTeam_ReferencedTwiceOrExported_IsNeverDuplicated()
    {
        var teamJson = """{"Id":"teams-everyone","Name":"Everyone","MemberUserIds":[],"ExternalSecurityGroups":[]}""";

        var exported = _graphBuilder.Build(await BuildInventoryAsync(ManualProcess("teams-everyone,Teams-everyone"), ("teams-everyone", "ConfigurableTeam", "teams-everyone.json", teamJson)));
        var referencedTwice = _graphBuilder.Build(await BuildInventoryAsync(ManualProcess("teams-everyone, TEAMS-EVERYONE")));

        exported.Resources.Single(r => r.Kind == OctopusResourceKind.Team).SourcePath.ShouldBe("teams-everyone.json");
        referencedTwice.Resources.Count(r => r.Kind == OctopusResourceKind.Team).ShouldBe(1);
        exported.Diagnostics.ShouldBeEmpty();
        referencedTwice.Diagnostics.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("feeds-builtin", true)]
    [InlineData("Feeds-BuiltIn", true)]
    [InlineData("feeds-builtin-0123456789ABCDEF0123456789ABCDEF", true)]
    [InlineData("feeds-builtin-releases", false)]
    [InlineData("Feeds-404", false)]
    public async Task BuiltInFeed_Synthesized_Theory(string feedId, bool expectSynthesized)
    {
        var processJson = """{"Id":"deploymentprocess-Projects-1","OwnerId":"Projects-1","Steps":[{"Id":"step-1","Name":"Deploy","Actions":[{"Id":"action-1","Name":"Deploy","ActionType":"Octopus.TentaclePackage","Packages":[{"Id":"pkg-1","PackageId":"App","FeedId":"__FEED__"}],"Properties":{}}],"Properties":{}}]}""".Replace("__FEED__", feedId);

        var graph = _graphBuilder.Build(await BuildInventoryAsync(("deploymentprocess-Projects-1", "DeploymentProcess", "deploymentprocess-Projects-1.json", processJson)));

        var feed = graph.Resources.SingleOrDefault(r => r.Kind == OctopusResourceKind.Feed);

        if (!expectSynthesized)
        {
            feed.ShouldBeNull();
            return;
        }

        feed.ShouldNotBeNull();
        feed.SourceId.ShouldBe(feedId);
        feed.Name.ShouldBe(OctopusBuiltInFeeds.BuiltInFeedName);
        feed.SourcePath.ShouldBe($"builtin/{feedId}");
        feed.GetSource<OctopusFeedDto>().FeedType.ShouldBe(OctopusBuiltInFeeds.BuiltInFeedType);
        graph.Diagnostics.ShouldBeEmpty();
    }

    [Fact]
    public async Task BuiltInFeed_ExportedOrReferencedTwice_IsNeverDuplicated()
    {
        var feedJson = """{"Id":"feeds-builtin","Name":"Octopus Server (built-in)","FeedType":"BuiltIn"}""";
        var processJson = """{"Id":"deploymentprocess-Projects-1","OwnerId":"Projects-1","Steps":[{"Id":"step-1","Name":"Deploy","Actions":[{"Id":"action-1","Name":"Deploy","ActionType":"Octopus.TentaclePackage","Packages":[{"Id":"pkg-1","PackageId":"App","FeedId":"feeds-builtin"},{"Id":"pkg-2","PackageId":"Other","FeedId":"FEEDS-BUILTIN"}],"Properties":{}}],"Properties":{}}]}""";

        var exported = _graphBuilder.Build(await BuildInventoryAsync(
            ("deploymentprocess-Projects-1", "DeploymentProcess", "deploymentprocess-Projects-1.json", processJson),
            ("feeds-builtin", "Feed", "feeds-builtin.json", feedJson)));
        var synthesized = _graphBuilder.Build(await BuildInventoryAsync(
            ("deploymentprocess-Projects-1", "DeploymentProcess", "deploymentprocess-Projects-1.json", processJson)));

        exported.Resources.Single(r => r.Kind == OctopusResourceKind.Feed).SourcePath.ShouldBe("feeds-builtin.json");
        synthesized.Resources.Count(r => r.Kind == OctopusResourceKind.Feed).ShouldBe(1);
    }

    [Theory]
    [InlineData("Octopus.Action.Package.FeedId")]
    [InlineData("Octopus.Action.Package.NuGetFeedId")]
    public async Task BuiltInFeed_InLegacyActionProperty_Synthesized(string propertyName)
    {
        var processJson = """{"Id":"deploymentprocess-Projects-1","OwnerId":"Projects-1","Steps":[{"Id":"step-1","Name":"Deploy","Actions":[{"Id":"action-1","Name":"Deploy","ActionType":"Octopus.TentaclePackage","Packages":[],"Properties":{"__PROP__":" feeds-builtin "}}],"Properties":{}}]}""".Replace("__PROP__", propertyName);

        var graph = _graphBuilder.Build(await BuildInventoryAsync(("deploymentprocess-Projects-1", "DeploymentProcess", "deploymentprocess-Projects-1.json", processJson)));

        var feed = graph.Resources.Single(r => r.Kind == OctopusResourceKind.Feed);
        feed.SourceId.ShouldBe("feeds-builtin");
        feed.GetSource<OctopusFeedDto>().FeedType.ShouldBe(OctopusBuiltInFeeds.BuiltInFeedType);
    }

    [Theory]
    [InlineData("Octopus.Manual", "Octopus.Action.Package.FeedId")]
    [InlineData("Octopus.Manual", "Octopus.Action.Package.NuGetFeedId")]
    [InlineData("Octopus.Script", "Octopus.Action.Package.NuGetFeedId")]
    [InlineData("Octopus.KubernetesDeployRawYaml", "Octopus.Action.Package.NuGetFeedId")]
    [InlineData("Octopus.HelmChartUpgrade", "Octopus.Action.Package.NuGetFeedId")]
    [InlineData("Octopus.WindowsService", "Octopus.Action.Package.FeedId")]
    public async Task LeftoverFeedProperty_UnreadByActionMapper_CreatesNoFeedReference(string actionType, string propertyName)
    {
        var processJson = """{"Id":"deploymentprocess-Projects-1","OwnerId":"Projects-1","Steps":[{"Id":"step-1","Name":"Step","Actions":[{"Id":"action-1","Name":"Action","ActionType":"__TYPE__","Packages":[],"Properties":{"__PROP__":"Feeds-404"}}],"Properties":{}}]}"""
            .Replace("__TYPE__", actionType)
            .Replace("__PROP__", propertyName);

        var graph = _graphBuilder.Build(await BuildInventoryAsync(("deploymentprocess-Projects-1", "DeploymentProcess", "deploymentprocess-Projects-1.json", processJson)));

        graph.References.ShouldNotContain(r => r.ReferenceKind == OctopusResourceReferenceKind.Feed);
    }

    [Theory]
    [InlineData("Octopus.Script")]
    [InlineData("Octopus.KubernetesDeployRawYaml")]
    [InlineData("Octopus.HelmChartUpgrade")]
    public async Task ActionPackageFeedIdProperty_ReadByActionMapper_CreatesFeedReference(string actionType)
    {
        var processJson = """{"Id":"deploymentprocess-Projects-1","OwnerId":"Projects-1","Steps":[{"Id":"step-1","Name":"Step","Actions":[{"Id":"action-1","Name":"Action","ActionType":"__TYPE__","Packages":[],"Properties":{"Octopus.Action.Package.FeedId":"feeds-builtin"}}],"Properties":{}}]}"""
            .Replace("__TYPE__", actionType);

        var graph = _graphBuilder.Build(await BuildInventoryAsync(("deploymentprocess-Projects-1", "DeploymentProcess", "deploymentprocess-Projects-1.json", processJson)));

        graph.References.ShouldContain(r => r.ReferenceKind == OctopusResourceReferenceKind.Feed && r.ToSourceId == "feeds-builtin");
        graph.Resources.ShouldContain(r => r.Kind == OctopusResourceKind.Feed && r.SourceId == "feeds-builtin");
    }

    [Fact]
    public async Task TentaclePackage_EmptyActionPackageFeedId_DoesNotFallBackToLeftoverNuGetFeedId()
    {
        var processJson = """{"Id":"deploymentprocess-Projects-1","OwnerId":"Projects-1","Steps":[{"Id":"step-1","Name":"Deploy","Actions":[{"Id":"action-1","Name":"Deploy","ActionType":"Octopus.TentaclePackage","Packages":[],"Properties":{"Octopus.Action.Package.FeedId":"","Octopus.Action.Package.NuGetFeedId":"Feeds-404"}}],"Properties":{}}]}""";

        var graph = _graphBuilder.Build(await BuildInventoryAsync(("deploymentprocess-Projects-1", "DeploymentProcess", "deploymentprocess-Projects-1.json", processJson)));

        graph.References.ShouldNotContain(r => r.ReferenceKind == OctopusResourceReferenceKind.Feed);
    }

    [Fact]
    public async Task Deployment_HasRequiredChannelReference()
    {
        var deploymentJson = """{"Id":"Deployments-1","ProjectId":"Projects-1","ChannelId":"Channels-1","EnvironmentId":"Environments-1","ReleaseId":"Releases-1","TaskId":"ServerTasks-1","DeployedToMachineIds":["Machines-1"]}""";

        var graph = _graphBuilder.Build(await BuildInventoryAsync(("Deployments-1", "Deployment", "Deployments-1.json", deploymentJson)));

        var channel = graph.References.Single(r => r.FromSourceId == "Deployments-1" && r.ReferenceKind == OctopusResourceReferenceKind.Channel);
        channel.ToSourceId.ShouldBe("Channels-1");
        channel.ToKind.ShouldBe(OctopusResourceKind.Channel);
        channel.IsRequired.ShouldBeTrue();
        channel.CreatesDependency.ShouldBeFalse();
        graph.References.ShouldNotContain(r => r.FromSourceId == "Deployments-1" && r.ReferenceKind == OctopusResourceReferenceKind.Machine, customMessage: "unmapped machines stay raw data on the deployment");
    }

    [Theory]
    [InlineData("8f3e-installation", "8f3e-installation")]
    [InlineData(null, null)]
    public async Task Build_ManifestInstallationId_IsCarriedOnTheGraph(string installationId, string expected)
    {
        var json = """{"Id":"Environments-1","Name":"Production"}""";
        var manifest = JsonSerializer.Serialize(new { SchemaVersions = Array.Empty<string>(), InstallationId = installationId, Entries = new[] { new { Id = "Environments-1", Name = "Environments-1", DocumentType = "StaticDeploymentEnvironment", ExportType = "FullDocument", DocumentSource = "Environments-1.json", ParentId = (string)null, Hash = Sha1(json) } } });
        var extraction = await _inputExtractor.ExtractJsonEntriesAsync([new("manifest.json", Encoding.UTF8.GetBytes(manifest)), new("Environments-1.json", Encoding.UTF8.GetBytes(json))]);

        var graph = _graphBuilder.Build(_inventoryBuilder.Build(extraction));

        graph.InstallationId.ShouldBe(expected);
    }

    // The export's id suffix is recorded as an export-source fingerprint only when the documents' SpaceId carries it;
    // REST-shaped documents (bare "Spaces-1") and files mixing two suffixes record none.
    [Theory]
    [InlineData("Spaces-1-0123456789abcdef0123456789abcdef", "Spaces-1-0123456789ABCDEF0123456789ABCDEF", "0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("Spaces-1-0123456789ABCDEF0123456789ABCDEF", null, "0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("Spaces-1", "Spaces-1", null)]
    [InlineData(null, null, null)]
    [InlineData("Spaces-1-0123456789ABCDEF0123456789ABCDEF", "Spaces-1-FEDCBA9876543210FEDCBA9876543210", null)]
    public async Task Build_ExportSourceId_IsTheSpaceIdSuffix(string firstSpaceId, string secondSpaceId, string expected)
    {
        var inventory = await BuildInventoryAsync(
            ("Environments-1", "StaticDeploymentEnvironment", "Environments-1.json", JsonSerializer.Serialize(new { Id = "Environments-1", Name = "Production", SpaceId = firstSpaceId })),
            ("Environments-2", "StaticDeploymentEnvironment", "Environments-2.json", JsonSerializer.Serialize(new { Id = "Environments-2", Name = "Staging", SpaceId = secondSpaceId })));

        _graphBuilder.Build(inventory).ExportSourceId.ShouldBe(expected);
    }

    private static (string Id, string DocumentType, string DocumentSource, string Json) ManualProcess(string responsibleTeamIds)
    {
        var processJson = JsonSerializer.Serialize(new
        {
            Id = "deploymentprocess-Projects-1",
            OwnerId = "Projects-1",
            Steps = new[] { new { Id = "Steps-1", Name = "Approve", Actions = new[] { new { Id = "Actions-1", Name = "Approve", ActionType = "Octopus.Manual", Properties = new Dictionary<string, string> { ["Octopus.Action.Manual.ResponsibleTeamIds"] = responsibleTeamIds } } } } }
        });

        return ("deploymentprocess-Projects-1", "DeploymentProcess", "deploymentprocess-Projects-1.json", processJson);
    }

    // ── Cloned projects: Octopus copies step, action and variable ids verbatim ──

    [Fact]
    public async Task Build_ProjectAndClone_SameChildIds_NoDuplicateBlocker_DistinctIds()
    {
        var graph = _graphBuilder.Build(await BuildInventoryAsync([.. ProjectDocuments("Projects-1"), .. ProjectDocuments("Projects-2")]));

        graph.Diagnostics.ShouldNotContain(d => d.Code == OctopusInputExtractionDiagnosticCodes.GraphDuplicateSourceId);
        graph.HasBlockers.ShouldBeFalse();

        foreach (var project in new[] { "Projects-1", "Projects-2" })
        {
            graph.Resources.Single(r => r.SourceId == $"{project}/step/{CloneStepId}").OwnerProjectId.ShouldBe(project);
            graph.Resources.Single(r => r.SourceId == $"{project}/action/{CloneActionId}").ParentSourceId.ShouldBe($"{project}/step/{CloneStepId}");
            graph.Resources.Single(r => r.SourceId == $"{project}/variable/{CloneVariableId}").ParentSourceId.ShouldBe($"variableset-{project}");
        }
    }

    // An Action scope names the action of the variable's own project: the clone's variable is scoped to the clone's action.
    [Fact]
    public async Task Build_ActionScopedVariable_ReferencesItsOwnProjectsAction()
    {
        var graph = _graphBuilder.Build(await BuildInventoryAsync([.. ProjectDocuments("Projects-1"), .. ProjectDocuments("Projects-2")]));

        var scopes = graph.References.Where(r => r.FromKind == OctopusResourceKind.Variable && r.ReferenceKind == OctopusResourceReferenceKind.DeploymentAction).ToList();

        scopes.Select(r => (r.FromSourceId, r.ToSourceId)).ShouldBe([($"Projects-1/variable/{CloneVariableId}", $"Projects-1/action/{CloneActionId}"), ($"Projects-2/variable/{CloneVariableId}", $"Projects-2/action/{CloneActionId}")], ignoreOrder: true);
    }

    // A child Octopus gives no id keeps its position under its parent (an action under a qualified step inherits its prefix).
    [Fact]
    public async Task Build_ChildWithoutOctopusId_KeepsPositionalFallback()
    {
        var processJson = """{"Id":"deploymentprocess-Projects-1","OwnerId":"Projects-1","Steps":[{"Id":"S1","Actions":[{"Name":"a"}]},{"Name":"no-id","Actions":[{"Name":"b"}]}]}""";
        var variablesJson = """{"Id":"variableset-Projects-1","OwnerId":"Projects-1","OwnerType":"Project","Variables":[{"Name":"NoId","Value":"x"}]}""";
        var lifecycleJson = """{"Id":"Lifecycles-1","Name":"Default","Phases":[{"Name":"Dev"}]}""";

        var graph = _graphBuilder.Build(await BuildInventoryAsync(("deploymentprocess-Projects-1", "DeploymentProcess", "p.json", processJson), ("variableset-Projects-1", "ProjectVariables", "v.json", variablesJson), ("Lifecycles-1", "Lifecycle", "l.json", lifecycleJson)));

        graph.Resources.Select(r => r.SourceId).ShouldBe(["deploymentprocess-Projects-1", "Projects-1/step/S1", "Projects-1/step/S1/action-1", "deploymentprocess-Projects-1/step-2", "deploymentprocess-Projects-1/step-2/action-1", "variableset-Projects-1", "variableset-Projects-1/variable-1", "Lifecycles-1", "Lifecycles-1/phase-1"], ignoreOrder: true);
    }

    // An export suffixes every id ("Projects-1-<sfx>"), the API does not: a child of either source lands on one source-map key.
    [Fact]
    public async Task Build_SuffixedExportAndRest_NormalizeToSameKey()
    {
        const string suffix = "0123456789ABCDEF0123456789ABCDEF";
        var bare = _graphBuilder.Build(await BuildInventoryAsync(ProjectDocuments("Projects-1")));
        var suffixed = _graphBuilder.Build(await BuildInventoryAsync(ProjectDocuments($"Projects-1-{suffix}")));

        ChildKeys(suffixed).ShouldBe(ChildKeys(bare));
        ChildKeys(bare).ShouldBe([$"PROJECTS-1/ACTION/{CloneActionId.ToUpperInvariant()}", $"PROJECTS-1/STEP/{CloneStepId.ToUpperInvariant()}", $"PROJECTS-1/VARIABLE/{CloneVariableId.ToUpperInvariant()}"]);
    }

    private const string CloneStepId = "6a0b1c2d-0000-4000-8000-000000000001";
    private const string CloneActionId = "6a0b1c2d-0000-4000-8000-000000000002";
    private const string CloneVariableId = "6a0b1c2d-0000-4000-8000-000000000003";

    private static List<string> ChildKeys(OctopusResourceGraph graph)
        => graph.Resources.Where(r => r.Kind is OctopusResourceKind.DeploymentStep or OctopusResourceKind.DeploymentAction or OctopusResourceKind.Variable).Select(r => Squid.Message.Models.OctopusImport.OctopusImportPriorMappings.Normalize(r.SourceId)).Order(StringComparer.Ordinal).ToList();

    // A project as Octopus clones it: the same step, action and variable ids under another project id.
    private static (string Id, string DocumentType, string DocumentSource, string Json)[] ProjectDocuments(string projectId)
    {
        var process = JsonSerializer.Serialize(new { Id = $"deploymentprocess-{projectId}", OwnerId = projectId, Steps = new[] { new { Id = CloneStepId, Name = "Deploy", Actions = new[] { new { Id = CloneActionId, Name = "Run", ActionType = "Octopus.Script" } } } } });
        var variables = JsonSerializer.Serialize(new { Id = $"variableset-{projectId}", OwnerId = projectId, OwnerType = "Project", Variables = new[] { new { Id = CloneVariableId, Name = "Url", Value = "x", Scope = new Dictionary<string, string[]> { ["Action"] = [CloneActionId] } } } });

        return [($"deploymentprocess-{projectId}", "DeploymentProcess", $"deploymentprocess-{projectId}.json", process), ($"variableset-{projectId}", "ProjectVariables", $"variableset-{projectId}.json", variables)];
    }

    private async Task<OctopusManifestInventoryResult> BuildInventoryAsync(params (string Id, string DocumentType, string DocumentSource, string Json)[] documents)
    {
        var archiveEntries = new List<OctopusExtractedArchiveEntry>
        {
            new("manifest.json", Encoding.UTF8.GetBytes(BuildManifestJson(documents)))
        };

        archiveEntries.AddRange(documents.Select(d => new OctopusExtractedArchiveEntry(d.DocumentSource, Encoding.UTF8.GetBytes(d.Json))));

        var extractionResult = await _inputExtractor.ExtractJsonEntriesAsync(archiveEntries);
        return _inventoryBuilder.Build(extractionResult);
    }

    private static string BuildManifestJson((string Id, string DocumentType, string DocumentSource, string Json)[] documents)
    {
        var manifest = new
        {
            SchemaVersions = Array.Empty<string>(),
            Entries = documents.Select(d => new
            {
                d.Id,
                Name = d.Id,
                d.DocumentType,
                ExportType = "FullDocument",
                d.DocumentSource,
                ParentId = (string)null,
                Hash = Sha1(d.Json)
            })
        };

        return JsonSerializer.Serialize(manifest);
    }

    private static string Sha1(string value)
    {
        var bytes = System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
