using System.Linq;
using System.Reflection;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Variables;
using Squid.Core.Services.Security;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Variable;
using Squid.UnitTests.Halibut.DataStreamStorage;

namespace Squid.UnitTests.Services.Deployments.PromptedVariables;

/// <summary>
/// A variable's prompt survives every copy the variable store makes: encrypting a set before it is saved, decrypting it when it is read (a
/// release snapshot reads it so), and masking a sensitive value for a read. A new property is guarded by reflection, so a copy cannot drop it again.
/// </summary>
public class VariablePromptRoundTripTests
{
    // Value is the one property each copy changes; the audit Created* fields were never copied and the store sets them.
    private static readonly string[] Changed = [nameof(Variable.Value), nameof(Variable.CreatedDate), nameof(Variable.CreatedBy)];

    private static Variable Prompted(bool sensitive) => new() { Id = 7, VariableSetId = 3, Name = "Db.Password", Value = "s3cret", Description = "the database", Type = VariableType.Password, IsSensitive = sensitive, SortOrder = 2, PromptLabel = "Database password", PromptDescription = "asked at deploy", PromptRequired = true, LastModifiedDate = DateTimeOffset.UnixEpoch, LastModifiedBy = 9 };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EncryptThenDecrypt_KeepsEveryPropertyButTheValuesForm(bool sensitive)
    {
        var encryption = DataStreamStorageTestSupport.Encryption();
        var original = Prompted(sensitive);

        var stored = (await encryption.EncryptSensitiveVariablesAsync([original], 3)).Single();
        var read = (await encryption.DecryptSensitiveVariablesAsync([stored], 3)).Single();

        foreach (var property in typeof(Variable).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite && !Changed.Contains(p.Name)))
        {
            property.GetValue(stored).ShouldBe(property.GetValue(original), $"encrypting dropped {property.Name}");
            property.GetValue(read).ShouldBe(property.GetValue(original), $"decrypting dropped {property.Name}");
        }

        read.Value.ShouldBe("s3cret");
    }

    [Fact]
    public void MaskingASensitiveValue_KeepsItsPrompt()
    {
        var masked = new SensitiveVariableHandler().MaskSensitiveValue(new VariableDto { Name = "Db.Password", Value = "s3cret", IsSensitive = true, PromptLabel = "Database password", PromptDescription = "asked at deploy", PromptRequired = true });

        (masked.Value, masked.PromptLabel, masked.PromptDescription, masked.PromptRequired).ShouldBe((MaskedSensitiveValues.Mask, "Database password", "asked at deploy", true));
    }
}
