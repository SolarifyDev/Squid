using Shouldly;
using Squid.Api.OpenApi;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.OpenApi;

/// <summary>
/// High fidelity: the canonical (v2) document is fetched from the real API host over HTTP and parsed with the OpenAPI 3 reader. Every secret a
/// caller sends to create or change a certificate, feed, package store, account, target, user or plan is marked <c>x-squid-secret</c> in it, so a
/// client (an AI agent above all) can tell a value it must never echo or store.
/// </summary>
[Trait("Category", "E2E")]
public class SecretInputsDocumentedE2ETests : IClassFixture<ApiHostE2EFixture<SecretInputsDocumentedE2ETests>>
{
    private readonly ApiHostE2EFixture<SecretInputsDocumentedE2ETests> _fixture;

    public SecretInputsDocumentedE2ETests(ApiHostE2EFixture<SecretInputsDocumentedE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Theory]
    [InlineData("CreateCertificateCommand", "password")]
    [InlineData("CreateCertificateCommand", "certificateData")]
    [InlineData("ReplaceCertificateCommand", "password")]
    [InlineData("ReplaceCertificateCommand", "certificateData")]
    [InlineData("CreateExternalFeedCommand", "password")]
    [InlineData("UpdateExternalFeedCommand", "passwordNewValue")]
    [InlineData("CreatePackageStoreCommand", "secrets")]
    [InlineData("UpdatePackageStoreCommand", "secrets")]
    [InlineData("TestPackageStoreSettingsCommand", "secrets")]
    [InlineData("CreateDeploymentAccountCommand", "credentials")]
    [InlineData("UpdateDeploymentAccountCommand", "credentials")]
    [InlineData("UpdateMachineCommand", "proxyPassword")]
    [InlineData("UpdateMachineCommand", "inlineGatewayToken")]
    [InlineData("UpdateMachineCommand", "inlineHooksToken")]
    [InlineData("CreateUserCommand", "password")]
    [InlineData("ChangePasswordCommand", "newPassword")]
    [InlineData("ApplyPlanCommand", "token")]
    [InlineData("CreateDeploymentCommand", "sensitiveFormValues")]
    public async Task TheCanonicalDocument_MarksTheSecretInput(string schema, string property)
    {
        var document = OpenApiHttp.Parse(await OpenApiHttp.ReadDocumentJsonAsync(_fixture, OpenApiDocuments.Canonical)).Document;

        document.Components.Schemas.ShouldContainKey(schema);
        document.Components.Schemas[schema].Properties.ShouldContainKey(property);
        document.Components.Schemas[schema].Properties[property].Extensions.ShouldContainKey(SecretFieldSchemaFilter.Extension, $"{schema}.{property}");
    }
}
