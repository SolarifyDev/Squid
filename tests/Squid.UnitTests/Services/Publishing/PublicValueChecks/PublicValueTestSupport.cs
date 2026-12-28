using System.Linq;
using System.Text;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Events;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Plans.Approvals;
using Squid.Core.Services.Publishing.Inspectors.Variables;
using Squid.Core.Services.Publishing.PublicValueChecks;
using Squid.Core.Services.Security;
using Squid.Message.Models.Events;

namespace Squid.UnitTests.Services.Publishing.PublicValueChecks;

/// <summary>The real rules about public values, over confirmations kept in memory.</summary>
internal sealed class PublicValueTestSupport
{
    public const int UserId = 42;

    private readonly Mock<IPersonBehindCall> _person = new();
    private readonly Mock<IEventService> _events = new();

    public PublicValueTestSupport()
    {
        _events.Setup(e => e.RecordAsync(It.IsAny<RecordEventRequest>(), It.IsAny<CancellationToken>())).Callback<RecordEventRequest, CancellationToken>((e, _) => Events.Add(e)).Returns(Task.CompletedTask);
    }

    public FakeConfirmations Stored { get; } = new();

    public List<RecordEventRequest> Events { get; } = [];

    public IPublicValueHasher Hasher { get; set; } = HasherWith("a key");

    public bool PersonIsThere { set => _person.Setup(p => p.IsThere).Returns(value); }

    public PublicValueGuard Guard
    {
        get
        {
            var user = new Mock<ICurrentUser>();
            user.Setup(u => u.Id).Returns(UserId);

            return new PublicValueGuard(Stored, Mock.Of<IUnitOfWork>(), Hasher, _person.Object, user.Object, _events.Object);
        }
    }

    /// <summary>A version with these environment files, recorded as an upload records it.</summary>
    public BuiltInPackage Package(string packageId, params (string File, string Text)[] files)
    {
        var package = new BuiltInPackage { SpaceId = 3, FeedId = 9, PackageId = packageId, Version = "1.0.0", Sha256 = "ab12" };

        package.PublicValues = PublicValueRecord.Of(new FoundPublicValues(files.SelectMany(f => PublicValues.Read(f.File, f.Text)).ToList(), []), package.SpaceId, packageId, package.Sha256, Hasher).Serialize();

        return package;
    }

    public static PublicValueHasher HasherWith(string key) => new(Mock.Of<IMasterKeyProvider>(k => k.GetActiveKey() == new MasterKeyEntry(0, Encoding.UTF8.GetBytes(key), true)));

    internal sealed class FakeConfirmations : IPublicValueConfirmations
    {
        public List<PublicValueConfirmation> Rows { get; } = [];

        public Task<List<string>> FindAsync(int feedId, IReadOnlyCollection<string> hashes, CancellationToken ct) => Task.FromResult(Rows.Where(r => r.FeedId == feedId && hashes.Contains(r.ValueHash)).Select(r => r.ValueHash).ToList());

        public Task AddAsync(IReadOnlyList<PublicValueConfirmation> confirmations, CancellationToken ct)
        {
            Rows.AddRange(confirmations);

            return Task.CompletedTask;
        }
    }
}
