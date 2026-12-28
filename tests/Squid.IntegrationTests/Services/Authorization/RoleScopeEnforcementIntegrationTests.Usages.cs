using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Certificates.Exceptions;
using Squid.Message.Commands.Deployments.Certificate;
using Squid.Message.Enums;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>A certificate two variables use, one of project 1 and one of project 2: deleting it is refused to everybody, and names a variable only to those who may see it.</summary>
public partial class RoleScopeEnforcementIntegrationTests
{
    private const string InProjectOne = "variable 'CertOfOne (variable set ";
    private const string InProjectTwo = "variable 'CertOfTwo (variable set ";
    private const string Unnamed = "something you cannot see";

    [Theory]
    [InlineData(ProjectAccess.Private, Holds.WholeSpace, true, false)]
    [InlineData(ProjectAccess.Private, Holds.GroupB, false, false)]
    [InlineData(ProjectAccess.Private, Holds.ProjectTwoInPerson, false, true)]
    [InlineData(ProjectAccess.Private, Holds.SpaceOwner, true, true)]
    [InlineData(ProjectAccess.FollowsSpace, Holds.WholeSpace, true, true)]
    public async Task CertificateInUse_NamesOnlyWhatTheCallerMaySee(ProjectAccess access, Holds holds, bool namesOne, bool namesTwo)
    {
        var w = await SeedAsync();
        var certificate = await CertificateUsedByBothProjectsAsync(w);
        await SetAccessAsync(w.Project2, access);
        await GiveAsync(holds, w);

        var refused = await Should.ThrowAsync<CertificateInUseException>(() => Run<IMediator>(m => m.SendAsync<DeleteCertificatesCommand, DeleteCertificatesResponse>(new DeleteCertificatesCommand { SpaceId = 1, Ids = [certificate] }), HolderScope));

        refused.Message.Contains(InProjectOne, StringComparison.Ordinal).ShouldBe(namesOne);
        refused.Message.Contains(InProjectTwo, StringComparison.Ordinal).ShouldBe(namesTwo);
        refused.Message.Contains(Unnamed, StringComparison.Ordinal).ShouldBe(!namesOne || !namesTwo);
        refused.Usages.Count.ShouldBe((namesOne ? 1 : 0) + (namesTwo ? 1 : 0) + (namesOne && namesTwo ? 0 : 1), "what is hidden is one entry, whatever it is and however much");
        (await Run<SquidDbContext, bool>(db => db.Set<Certificate>().AnyAsync(c => c.Id == certificate))).ShouldBeTrue();
    }

    private Task<int> CertificateUsedByBothProjectsAsync(World w) => Run<SquidDbContext, int>(async db =>
    {
        var certificate = db.Set<Certificate>().Add(new Certificate { SpaceId = 1, Name = "Shared", CertificateData = "unused", Thumbprint = "unused" }).Entity;
        await db.SaveChangesAsync();

        foreach (var (set, name) in new[] { (w.VariableSet1, "CertOfOne"), (w.VariableSet2, "CertOfTwo") }) db.Set<Variable>().Add(new Variable { VariableSetId = set, Name = name, Value = $"{certificate.Id}", Type = VariableType.Certificate });
        await db.SaveChangesAsync();

        return certificate.Id;
    });
}
