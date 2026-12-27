using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Certificates;
using Squid.Core.Services.Deployments.Certificates.Exceptions;
using Squid.Core.Services.Events;
using Squid.Core.Services.Spaces;
using Squid.Core.Services.Spaces.Exceptions;
using Squid.Message.Commands.Deployments.Certificate;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Certificate;
using Squid.Message.Models.Events;
using Squid.Message.Requests.Deployments.Certificate;

namespace Squid.UnitTests.Services.Deployments.Certificates;

public class CertificateServiceTests
{
    private readonly Mock<ICertificateDataProvider> _dataProvider = new();
    private readonly Mock<ISpaceReferenceValidator> _spaceReferences = new();
    private readonly IMapper _mapper;
    private readonly CertificateService _service;

    public CertificateServiceTests()
    {
        var config = new MapperConfiguration(cfg => cfg.AddProfile<CertificateMapping>());
        _mapper = config.CreateMapper();
        _service = new CertificateService(_mapper, _dataProvider.Object, _spaceReferences.Object);
    }

    // === Test Certificate Generators ===

    private static (byte[] pfxBytes, string password, X509Certificate2 cert) GenerateSelfSignedPfx(
        string cn = "Test Certificate",
        string o = null,
        int validDays = 365,
        bool includePrivateKey = true,
        string password = "test-password")
    {
        var subject = o != null ? $"CN={cn}, O={o}" : $"CN={cn}";

        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, false));

        var cert = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(validDays));

        byte[] pfxBytes;

        if (includePrivateKey)
        {
            pfxBytes = cert.Export(X509ContentType.Pfx, password);
        }
        else
        {
            pfxBytes = cert.Export(X509ContentType.Pfx, password);
        }

        return (pfxBytes, password, cert);
    }

    private static (byte[] pfxBytes, string password, X509Certificate2 cert) GenerateSelfSignedPfxWithSan(
        string cn = "Test Certificate",
        string[] dnsNames = null)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN={cn}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        if (dnsNames != null)
        {
            var sanBuilder = new SubjectAlternativeNameBuilder();

            foreach (var dns in dnsNames)
                sanBuilder.AddDnsName(dns);

            request.CertificateExtensions.Add(sanBuilder.Build());
        }

        var cert = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(365));

        var password = "test-password";
        var pfxBytes = cert.Export(X509ContentType.Pfx, password);

        return (pfxBytes, password, cert);
    }

    private static byte[] GenerateDerBytes(string cn = "Test DER Certificate")
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN={cn}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        var cert = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(365));

        return cert.Export(X509ContentType.Cert);
    }

    private static byte[] GeneratePemBytes(string cn = "Test PEM Certificate")
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN={cn}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        var cert = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(365));

        var pem = cert.ExportCertificatePem();
        return Encoding.UTF8.GetBytes(pem);
    }

    private static (byte[] pfxBytes, string password) GenerateExpiredPfx()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=Expired Certificate", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        var cert = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-365),
            DateTimeOffset.UtcNow.AddDays(-1));

        var password = "test-password";
        return (cert.Export(X509ContentType.Pfx, password), password);
    }

    // === CreateCertificateAsync — PFX Format ===

    // === What cannot be read or made says so in Squid's words, with the library's inside for the log ===

    private const string NotBase64 = "The certificate data is not valid base64.";
    private const string NotReadable = "The file could not be read as a certificate. Check the file and its password.";

    [Theory]
    [InlineData(true, "not base64!", NotBase64)]
    [InlineData(false, "not base64!", NotBase64)]
    [InlineData(true, "no certificate", NotReadable)]
    [InlineData(false, "no certificate", NotReadable)]
    [InlineData(true, "broken pem", NotReadable)]
    [InlineData(false, "broken pem", NotReadable)]
    [InlineData(true, "wrong password", NotReadable)]
    [InlineData(false, "wrong password", NotReadable)]
    [InlineData(false, "nothing", NotReadable)]
    public async Task ACertificateThatCannotBeRead_SaysWhatToCheck_WhenCreatedAndWhenReplaced(bool create, string given, string expected)
    {
        var data = given switch
        {
            "no certificate" => Convert.ToBase64String("hello"u8),
            "broken pem" => Convert.ToBase64String("-----BEGIN CERTIFICATE-----\nAAAA\n-----END CERTIFICATE-----"u8),
            "wrong password" => Convert.ToBase64String(GenerateSelfSignedPfx().pfxBytes),
            "nothing" => null,
            _ => given
        };

        _dataProvider.Setup(p => p.GetCertificateByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Certificate());

        var refused = await Should.ThrowAsync<CertificateUnusableException>(() => create
            ? _service.CreateCertificateAsync(new CreateCertificateCommand { Name = "c", CertificateData = data, Password = "another" }, CancellationToken.None)
            : (Task)_service.ReplaceCertificateAsync(new ReplaceCertificateCommand { Id = 1, CertificateData = data, Password = "another" }, CancellationToken.None));

        refused.Message.ShouldBe(expected);
        refused.InnerException.ShouldNotBeNull();
    }

    [Theory]
    [InlineData("a\", b", null, 30)]
    [InlineData("shop", "not a host name \u0001..", 30)]
    [InlineData("shop", null, int.MaxValue)]
    [InlineData("shop", null, -30)]
    public async Task ACertificateThatCannotBeMade_SaysWhatToCheck(string commonName, string alternativeName, int days)
    {
        var command = new CreateCertificateCommand { Name = "c", CommonName = commonName, ValidityDays = days, SubjectAlternativeNames = alternativeName == null ? null : [alternativeName] };

        var refused = await Should.ThrowAsync<CertificateUnusableException>(() => _service.CreateCertificateAsync(command, CancellationToken.None));

        refused.Message.ShouldBe("No certificate could be made from these values. Check the name, the alternative names and the number of days.");
        refused.InnerException.ShouldNotBeNull();
    }

    [Fact]
    public async Task CreateCertificateAsync_Pfx_ParsesThumbprint()
    {
        var (pfxBytes, password, cert) = GenerateSelfSignedPfx();

        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(MakeCreateCommand(pfxBytes, password), CancellationToken.None);

        @event.Data.Thumbprint.ShouldBe(cert.Thumbprint);
    }

    [Fact]
    public async Task CreateCertificateAsync_Pfx_DetectsFormatAsPkcs12()
    {
        var (pfxBytes, password, _) = GenerateSelfSignedPfx();

        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(MakeCreateCommand(pfxBytes, password), CancellationToken.None);

        @event.Data.CertificateDataFormat.ShouldBe(CertificateDataFormat.Pkcs12);
    }

    [Fact]
    public async Task CreateCertificateAsync_Pfx_ParsesSubjectDistinguishedName()
    {
        var (pfxBytes, password, _) = GenerateSelfSignedPfx(cn: "My App Cert");

        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(MakeCreateCommand(pfxBytes, password), CancellationToken.None);

        @event.Data.SubjectDistinguishedName.ShouldContain("CN=My App Cert");
    }

    [Fact]
    public async Task CreateCertificateAsync_Pfx_ExtractsSubjectCommonName()
    {
        var (pfxBytes, password, _) = GenerateSelfSignedPfx(cn: "My App Cert");

        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(MakeCreateCommand(pfxBytes, password), CancellationToken.None);

        @event.Data.SubjectCommonName.ShouldBe("My App Cert");
    }

    [Fact]
    public async Task CreateCertificateAsync_Pfx_SelfSignedIsTrue()
    {
        var (pfxBytes, password, _) = GenerateSelfSignedPfx();

        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(MakeCreateCommand(pfxBytes, password), CancellationToken.None);

        @event.Data.SelfSigned.ShouldBeTrue();
    }

    [Fact]
    public async Task CreateCertificateAsync_Pfx_ParsesValidityPeriod()
    {
        var (pfxBytes, password, cert) = GenerateSelfSignedPfx(validDays: 365);

        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(MakeCreateCommand(pfxBytes, password), CancellationToken.None);

        @event.Data.NotBefore.ShouldBeLessThan(DateTimeOffset.UtcNow);
        @event.Data.NotAfter.ShouldBeGreaterThan(DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task CreateCertificateAsync_Pfx_HasPrivateKeyIsTrue()
    {
        var (pfxBytes, password, _) = GenerateSelfSignedPfx();

        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(MakeCreateCommand(pfxBytes, password), CancellationToken.None);

        @event.Data.HasPrivateKey.ShouldBeTrue();
    }

    [Fact]
    public async Task CreateCertificateAsync_Pfx_ParsesSerialNumber()
    {
        var (pfxBytes, password, cert) = GenerateSelfSignedPfx();

        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(MakeCreateCommand(pfxBytes, password), CancellationToken.None);

        @event.Data.SerialNumber.ShouldNotBeNullOrEmpty();
        @event.Data.SerialNumber.ShouldBe(cert.SerialNumber);
    }

    [Fact]
    public async Task CreateCertificateAsync_Pfx_ParsesSignatureAlgorithm()
    {
        var (pfxBytes, password, _) = GenerateSelfSignedPfx();

        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(MakeCreateCommand(pfxBytes, password), CancellationToken.None);

        @event.Data.SignatureAlgorithmName.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task CreateCertificateAsync_Pfx_ParsesVersionIs3()
    {
        var (pfxBytes, password, _) = GenerateSelfSignedPfx();

        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(MakeCreateCommand(pfxBytes, password), CancellationToken.None);

        @event.Data.Version.ShouldBe(3);
    }

    [Fact]
    public async Task CreateCertificateAsync_Pfx_IssuerMatchesSubjectForSelfSigned()
    {
        var (pfxBytes, password, _) = GenerateSelfSignedPfx(cn: "Self Signed");

        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(MakeCreateCommand(pfxBytes, password), CancellationToken.None);

        @event.Data.IssuerDistinguishedName.ShouldBe(@event.Data.SubjectDistinguishedName);
        @event.Data.IssuerCommonName.ShouldBe("Self Signed");
    }

    // === CreateCertificateAsync — PEM Format ===

    [Fact]
    public async Task CreateCertificateAsync_Pem_DetectsFormatAsPem()
    {
        var pemBytes = GeneratePemBytes();

        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(MakeCreateCommand(pemBytes, null), CancellationToken.None);

        @event.Data.CertificateDataFormat.ShouldBe(CertificateDataFormat.Pem);
    }

    [Fact]
    public async Task CreateCertificateAsync_Pem_ParsesThumbprint()
    {
        var pemBytes = GeneratePemBytes(cn: "PEM Test");

        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(MakeCreateCommand(pemBytes, null), CancellationToken.None);

        @event.Data.Thumbprint.ShouldNotBeNullOrEmpty();
        @event.Data.SubjectCommonName.ShouldBe("PEM Test");
    }

    [Fact]
    public async Task CreateCertificateAsync_Pem_HasPrivateKeyIsFalse()
    {
        var pemBytes = GeneratePemBytes();

        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(MakeCreateCommand(pemBytes, null), CancellationToken.None);

        @event.Data.HasPrivateKey.ShouldBeFalse();
    }

    // === CreateCertificateAsync — DER Format ===

    [Fact]
    public async Task CreateCertificateAsync_Der_DetectsFormatAsDer()
    {
        var derBytes = GenerateDerBytes();

        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(MakeCreateCommand(derBytes, null), CancellationToken.None);

        @event.Data.CertificateDataFormat.ShouldBe(CertificateDataFormat.Der);
    }

    [Fact]
    public async Task CreateCertificateAsync_Der_ParsesSubjectCommonName()
    {
        var derBytes = GenerateDerBytes(cn: "DER Test");

        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(MakeCreateCommand(derBytes, null), CancellationToken.None);

        @event.Data.SubjectCommonName.ShouldBe("DER Test");
    }

    [Fact]
    public async Task CreateCertificateAsync_Der_HasPrivateKeyIsFalse()
    {
        var derBytes = GenerateDerBytes();

        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(MakeCreateCommand(derBytes, null), CancellationToken.None);

        @event.Data.HasPrivateKey.ShouldBeFalse();
    }

    // === CreateCertificateAsync — SAN Extension ===

    [Fact]
    public async Task CreateCertificateAsync_WithSan_ParsesSubjectAlternativeNames()
    {
        var (pfxBytes, password, _) = GenerateSelfSignedPfxWithSan(
            cn: "SAN Test",
            dnsNames: new[] { "example.com", "*.example.com" });

        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(MakeCreateCommand(pfxBytes, password), CancellationToken.None);

        @event.Data.SubjectAlternativeNames.ShouldNotBeNull();
        @event.Data.SubjectAlternativeNames.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task CreateCertificateAsync_WithoutSan_SubjectAlternativeNamesIsEmpty()
    {
        var (pfxBytes, password, _) = GenerateSelfSignedPfx();

        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(MakeCreateCommand(pfxBytes, password), CancellationToken.None);

        @event.Data.SubjectAlternativeNames.ShouldBeEmpty();
    }

    // === CreateCertificateAsync — Expired Certificate ===

    [Fact]
    public async Task CreateCertificateAsync_ExpiredCert_IsExpiredIsTrue()
    {
        var (pfxBytes, password) = GenerateExpiredPfx();

        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(MakeCreateCommand(pfxBytes, password), CancellationToken.None);

        @event.Data.IsExpired.ShouldBeTrue();
        @event.Data.NotAfter.ShouldBeLessThan(DateTimeOffset.UtcNow);
    }

    // === CreateCertificateAsync — Command Fields ===

    [Fact]
    public async Task CreateCertificateAsync_SetsNameFromCommand()
    {
        var (pfxBytes, password, _) = GenerateSelfSignedPfx();

        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(
            MakeCreateCommand(pfxBytes, password, name: "Production SSL"), CancellationToken.None);

        @event.Data.Name.ShouldBe("Production SSL");
    }

    [Fact]
    public async Task CreateCertificateAsync_SetsEnvironmentIds()
    {
        var (pfxBytes, password, _) = GenerateSelfSignedPfx();

        SetupAddCapture();

        var command = MakeCreateCommand(pfxBytes, password);
        command.EnvironmentIds = new List<int> { 1, 3, 5 };

        var @event = await _service.CreateCertificateAsync(command, CancellationToken.None);

        @event.Data.EnvironmentIds.ShouldBe(new List<int> { 1, 3, 5 });
    }

    [Fact]
    public async Task CreateCertificateAsync_NullEnvironmentIds_ReturnsEmptyList()
    {
        var (pfxBytes, password, _) = GenerateSelfSignedPfx();

        SetupAddCapture();

        var command = MakeCreateCommand(pfxBytes, password);
        command.EnvironmentIds = null;

        var @event = await _service.CreateCertificateAsync(command, CancellationToken.None);

        @event.Data.EnvironmentIds.ShouldBeEmpty();
    }

    [Fact]
    public async Task CreateCertificateAsync_PasswordHasValueIsTrue_WhenPasswordProvided()
    {
        var (pfxBytes, password, _) = GenerateSelfSignedPfx();

        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(MakeCreateCommand(pfxBytes, password), CancellationToken.None);

        @event.Data.PasswordHasValue.ShouldBeTrue();
    }

    [Fact]
    public async Task CreateCertificateAsync_PasswordHasValueIsFalse_WhenNoPassword()
    {
        var pemBytes = GeneratePemBytes();

        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(MakeCreateCommand(pemBytes, null), CancellationToken.None);

        @event.Data.PasswordHasValue.ShouldBeFalse();
    }

    [Fact]
    public async Task CreateCertificateAsync_DoesNotExposeCertificateDataInDto()
    {
        var (pfxBytes, password, _) = GenerateSelfSignedPfx();

        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(MakeCreateCommand(pfxBytes, password), CancellationToken.None);

        var dto = @event.Data;
        var dtoType = typeof(CertificateDto);

        dtoType.GetProperty("CertificateData").ShouldBeNull();
        dtoType.GetProperty("Password").ShouldBeNull();
    }

    [Fact]
    public async Task CreateCertificateAsync_CallsAddOnDataProvider()
    {
        var (pfxBytes, password, _) = GenerateSelfSignedPfx();

        SetupAddCapture();

        await _service.CreateCertificateAsync(MakeCreateCommand(pfxBytes, password), CancellationToken.None);

        _dataProvider.Verify(
            p => p.AddCertificateAsync(It.IsAny<Certificate>(), true, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // === Same-space environment references ===

    [Fact]
    public async Task CreateCertificateAsync_ChecksEveryEnvironmentInTheCommandSpace()
    {
        var (pfxBytes, password, _) = GenerateSelfSignedPfx();
        var command = MakeCreateCommand(pfxBytes, password);
        command.SpaceId = 3;
        command.EnvironmentIds = [5, 6];

        await _service.CreateCertificateAsync(command, CancellationToken.None);

        _spaceReferences.Verify(v => v.EnsureInSpaceAsync(3, ResourceKind.Environment, command.EnvironmentIds, It.Is<IEnumerable<int>>(stored => !stored.Any()), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UpdateCertificateAsync_ChecksAgainstTheStoredSpace_KeepingTheStoredEnvironments()
    {
        var entity = CreateExistingCertificateEntity();
        entity.SpaceId = 3;
        entity.EnvironmentIds = "[8,9]";
        _dataProvider.Setup(p => p.GetCertificateByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(entity);
        var command = new UpdateCertificateCommand { Id = 1, SpaceId = 99, Name = "n", EnvironmentIds = [8, 10] };

        await _service.UpdateCertificateAsync(command, CancellationToken.None);

        _spaceReferences.Verify(v => v.EnsureInSpaceAsync(3, ResourceKind.Environment, command.EnvironmentIds, It.Is<IEnumerable<int>>(stored => stored.SequenceEqual(new[] { 8, 9 })), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefusedEnvironments_WriteNothing(bool isCreate)
    {
        var (pfxBytes, password, _) = GenerateSelfSignedPfx();
        _dataProvider.Setup(p => p.GetCertificateByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(CreateExistingCertificateEntity());
        _spaceReferences.Setup(v => v.EnsureInSpaceAsync(It.IsAny<int>(), It.IsAny<ResourceKind>(), It.IsAny<IEnumerable<int>>(), It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>())).ThrowsAsync(new ReferencesOutsideSpaceException(1, ResourceKind.Environment, [20]));

        Func<Task> write = isCreate ? () => _service.CreateCertificateAsync(MakeCreateCommand(pfxBytes, password), CancellationToken.None) : () => _service.UpdateCertificateAsync(new UpdateCertificateCommand { Id = 1, Name = "n", EnvironmentIds = [20] }, CancellationToken.None);

        await Should.ThrowAsync<ReferencesOutsideSpaceException>(write);

        _dataProvider.Verify(p => p.AddCertificateAsync(It.IsAny<Certificate>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _dataProvider.Verify(p => p.UpdateCertificateAsync(It.IsAny<Certificate>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // === UpdateCertificateAsync ===

    [Fact]
    public async Task UpdateCertificateAsync_UpdatesNameAndNotes()
    {
        var entity = CreateExistingCertificateEntity();

        _dataProvider.Setup(p => p.GetCertificateByIdAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(entity);
        _dataProvider.Setup(p => p.UpdateCertificateAsync(It.IsAny<Certificate>(), true, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var command = new UpdateCertificateCommand
        {
            Id = 1,
            Name = "Updated Name",
            Notes = "Updated Notes",
            EnvironmentIds = new List<int> { 2, 4 }
        };

        var @event = await _service.UpdateCertificateAsync(command, CancellationToken.None);

        @event.Data.Name.ShouldBe("Updated Name");
        @event.Data.EnvironmentIds.ShouldBe(new List<int> { 2, 4 });
    }

    [Fact]
    public async Task UpdateCertificateAsync_DescribesTheChangedFields_AndNeverTheSecrets()
    {
        var annotator = new Mock<IDocumentChangeAnnotator>();
        var service = new CertificateService(_mapper, _dataProvider.Object, _spaceReferences.Object, annotator.Object);
        var entity = CreateExistingCertificateEntity();

        _dataProvider.Setup(p => p.GetCertificateByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(entity);

        await service.UpdateCertificateAsync(new UpdateCertificateCommand { Id = 1, Name = "Renamed", Notes = entity.Notes, EnvironmentIds = new List<int> { 7 } }, CancellationToken.None);

        var invocation = annotator.Invocations.ShouldHaveSingleItem();
        invocation.Arguments[0].ShouldBeSameAs(entity);

        var changes = ((IReadOnlyList<DocumentFieldChange>)invocation.Arguments[1]).ToList();
        changes.Select(c => c.Field).ShouldBe(new[] { "Name", "EnvironmentIds" }, ignoreOrder: true);
        changes.ShouldContain(c => c.Field == "EnvironmentIds" && c.NewValue == "[7]");
    }

    [Fact]
    public async Task UpdateCertificateAsync_PreservesX509Metadata()
    {
        var entity = CreateExistingCertificateEntity();

        _dataProvider.Setup(p => p.GetCertificateByIdAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(entity);
        _dataProvider.Setup(p => p.UpdateCertificateAsync(It.IsAny<Certificate>(), true, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var command = new UpdateCertificateCommand { Id = 1, Name = "New Name" };

        var @event = await _service.UpdateCertificateAsync(command, CancellationToken.None);

        @event.Data.Thumbprint.ShouldBe("AABBCCDD");
        @event.Data.SubjectCommonName.ShouldBe("Original CN");
    }

    [Fact]
    public async Task UpdateCertificateAsync_NotFound_Throws()
    {
        _dataProvider.Setup(p => p.GetCertificateByIdAsync(999, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Certificate)null);

        var command = new UpdateCertificateCommand { Id = 999, Name = "X" };

        await Should.ThrowAsync<Exception>(
            () => _service.UpdateCertificateAsync(command, CancellationToken.None));
    }

    // === ReplaceCertificateAsync ===

    [Fact]
    public async Task ReplaceCertificateAsync_CreatesNewEntityWithParsedMetadata()
    {
        var original = CreateExistingCertificateEntity();
        var (pfxBytes, password, newCert) = GenerateSelfSignedPfx(cn: "Replacement Cert");

        _dataProvider.Setup(p => p.GetCertificateByIdAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(original);
        _dataProvider.Setup(p => p.AddCertificateAsync(It.IsAny<Certificate>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _dataProvider.Setup(p => p.UpdateCertificateAsync(It.IsAny<Certificate>(), true, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var command = new ReplaceCertificateCommand
        {
            Id = 1,
            CertificateData = Convert.ToBase64String(pfxBytes),
            Password = password
        };

        var @event = await _service.ReplaceCertificateAsync(command, CancellationToken.None);

        @event.Data.Thumbprint.ShouldBe(newCert.Thumbprint);
        @event.Data.SubjectCommonName.ShouldBe("Replacement Cert");
    }

    [Fact]
    public async Task ReplaceCertificateAsync_InheritsNameAndNotesFromOriginal()
    {
        var original = CreateExistingCertificateEntity();
        original.Name = "Inherited Name";
        original.Notes = "Inherited Notes";

        var (pfxBytes, password, _) = GenerateSelfSignedPfx();

        _dataProvider.Setup(p => p.GetCertificateByIdAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(original);
        _dataProvider.Setup(p => p.AddCertificateAsync(It.IsAny<Certificate>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _dataProvider.Setup(p => p.UpdateCertificateAsync(It.IsAny<Certificate>(), true, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var command = new ReplaceCertificateCommand
        {
            Id = 1,
            CertificateData = Convert.ToBase64String(pfxBytes),
            Password = password
        };

        var @event = await _service.ReplaceCertificateAsync(command, CancellationToken.None);

        @event.Data.Name.ShouldBe("Inherited Name");
    }

    [Fact]
    public async Task ReplaceCertificateAsync_ArchivesOriginal()
    {
        var original = CreateExistingCertificateEntity();
        var (pfxBytes, password, _) = GenerateSelfSignedPfx();

        _dataProvider.Setup(p => p.GetCertificateByIdAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(original);
        _dataProvider.Setup(p => p.AddCertificateAsync(It.IsAny<Certificate>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _dataProvider.Setup(p => p.UpdateCertificateAsync(It.IsAny<Certificate>(), true, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var command = new ReplaceCertificateCommand
        {
            Id = 1,
            CertificateData = Convert.ToBase64String(pfxBytes),
            Password = password
        };

        await _service.ReplaceCertificateAsync(command, CancellationToken.None);

        original.Archived.ShouldNotBeNull();
    }

    [Fact]
    public async Task ReplaceCertificateAsync_InheritsEnvironmentIds()
    {
        var original = CreateExistingCertificateEntity();
        original.EnvironmentIds = "[1,3,5]";

        var (pfxBytes, password, _) = GenerateSelfSignedPfx();

        _dataProvider.Setup(p => p.GetCertificateByIdAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(original);
        _dataProvider.Setup(p => p.AddCertificateAsync(It.IsAny<Certificate>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _dataProvider.Setup(p => p.UpdateCertificateAsync(It.IsAny<Certificate>(), true, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var command = new ReplaceCertificateCommand
        {
            Id = 1,
            CertificateData = Convert.ToBase64String(pfxBytes),
            Password = password
        };

        var @event = await _service.ReplaceCertificateAsync(command, CancellationToken.None);

        @event.Data.EnvironmentIds.ShouldBe(new List<int> { 1, 3, 5 });
    }

    [Fact]
    public async Task ReplaceCertificateAsync_NotFound_Throws()
    {
        _dataProvider.Setup(p => p.GetCertificateByIdAsync(999, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Certificate)null);

        var command = new ReplaceCertificateCommand
        {
            Id = 999,
            CertificateData = Convert.ToBase64String(GeneratePemBytes()),
            Password = null
        };

        await Should.ThrowAsync<Exception>(
            () => _service.ReplaceCertificateAsync(command, CancellationToken.None));
    }

    // === DeleteCertificatesAsync ===

    [Fact]
    public async Task DeleteCertificatesAsync_CertificateStillUsed_IsRefused_AndNothingIsDeleted()
    {
        var finder = new Mock<Squid.Core.Services.Deployments.Usage.IResourceUsageFinder>();
        var service = new CertificateService(_mapper, _dataProvider.Object, _spaceReferences.Object, usageFinder: finder.Object);
        var usage = new Squid.Message.Models.Deployments.Usage.ResourceUsage { ResourceId = 4, UsedByKind = "variable", UsedById = 8, UsedByName = "Tls" };

        _dataProvider.Setup(p => p.GetCertificatesByIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<Certificate> { new() { Id = 4 } });
        finder.Setup(f => f.FindCertificateUsagesAsync(It.Is<IReadOnlyCollection<int>>(ids => ids.Single() == 4), It.IsAny<CancellationToken>())).ReturnsAsync(new List<Squid.Message.Models.Deployments.Usage.ResourceUsage> { usage });

        var ex = await Should.ThrowAsync<Squid.Core.Services.Deployments.Certificates.Exceptions.CertificateInUseException>(() => service.DeleteCertificatesAsync(new DeleteCertificatesCommand { Ids = new List<int> { 4 } }, CancellationToken.None));

        ex.Usages.ShouldHaveSingleItem().ShouldBe(usage);
        _dataProvider.Verify(p => p.DeleteCertificatesAsync(It.IsAny<List<Certificate>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DeleteCertificatesAsync_AllFound_NoFailIds()
    {
        var entities = new List<Certificate>
        {
            new() { Id = 1 },
            new() { Id = 2 }
        };

        _dataProvider.Setup(p => p.GetCertificatesByIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(entities);
        _dataProvider.Setup(p => p.DeleteCertificatesAsync(It.IsAny<List<Certificate>>(), true, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var command = new DeleteCertificatesCommand { Ids = new List<int> { 1, 2 } };

        var @event = await _service.DeleteCertificatesAsync(command, CancellationToken.None);

        @event.Data.FailIds.ShouldBeEmpty();
    }

    [Fact]
    public async Task DeleteCertificatesAsync_PartiallyFound_ReturnsFailIds()
    {
        var entities = new List<Certificate> { new() { Id = 1 } };

        _dataProvider.Setup(p => p.GetCertificatesByIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(entities);
        _dataProvider.Setup(p => p.DeleteCertificatesAsync(It.IsAny<List<Certificate>>(), true, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var command = new DeleteCertificatesCommand { Ids = new List<int> { 1, 2, 3 } };

        var @event = await _service.DeleteCertificatesAsync(command, CancellationToken.None);

        @event.Data.FailIds.ShouldBe(new List<int> { 2, 3 });
    }

    // === GetCertificatesAsync ===

    [Fact]
    public async Task GetCertificatesAsync_ReturnsPaginatedResults()
    {
        var entities = new List<Certificate>
        {
            CreateExistingCertificateEntity(id: 1, name: "Cert A"),
            CreateExistingCertificateEntity(id: 2, name: "Cert B")
        };

        _dataProvider.Setup(p => p.GetCertificatePagingAsync(null, 1, 20, It.IsAny<CancellationToken>()))
            .ReturnsAsync((2, entities));

        var request = new GetCertificatesRequest { PageIndex = 1, PageSize = 20 };

        var response = await _service.GetCertificatesAsync(request, CancellationToken.None);

        response.Data.Count.ShouldBe(2);
        response.Data.Certificates.Count.ShouldBe(2);
        response.Data.Certificates[0].Name.ShouldBe("Cert A");
        response.Data.Certificates[1].Name.ShouldBe("Cert B");
    }

    // === AutoMapper — CSV to List Conversion ===

    [Fact]
    public void Mapper_EnvironmentIds_JsonToList()
    {
        var entity = CreateExistingCertificateEntity();
        entity.EnvironmentIds = "[1,2,3]";

        var dto = _mapper.Map<CertificateDto>(entity);

        dto.EnvironmentIds.ShouldBe(new List<int> { 1, 2, 3 });
    }

    [Fact]
    public void Mapper_EnvironmentIds_NullToEmptyList()
    {
        var entity = CreateExistingCertificateEntity();
        entity.EnvironmentIds = null;

        var dto = _mapper.Map<CertificateDto>(entity);

        dto.EnvironmentIds.ShouldBeEmpty();
    }

    [Fact]
    public void Mapper_SubjectAlternativeNames_CsvToList()
    {
        var entity = CreateExistingCertificateEntity();
        entity.SubjectAlternativeNames = "DNS Name=example.com,DNS Name=*.example.com";

        var dto = _mapper.Map<CertificateDto>(entity);

        dto.SubjectAlternativeNames.Count.ShouldBe(2);
    }

    [Fact]
    public void Mapper_SubjectAlternativeNames_NullToEmptyList()
    {
        var entity = CreateExistingCertificateEntity();
        entity.SubjectAlternativeNames = null;

        var dto = _mapper.Map<CertificateDto>(entity);

        dto.SubjectAlternativeNames.ShouldBeEmpty();
    }

    [Fact]
    public void Mapper_IsExpired_ComputedFromEntity()
    {
        var entity = CreateExistingCertificateEntity();
        entity.NotAfter = DateTimeOffset.UtcNow.AddDays(-1);

        var dto = _mapper.Map<CertificateDto>(entity);

        dto.IsExpired.ShouldBeTrue();
    }

    [Fact]
    public void Mapper_PasswordHasValue_MappedFromEntity()
    {
        var entity = CreateExistingCertificateEntity();
        entity.Password = "secret";

        var dto = _mapper.Map<CertificateDto>(entity);

        dto.PasswordHasValue.ShouldBeTrue();
    }

    [Fact]
    public void Mapper_PasswordHasValue_FalseWhenNull()
    {
        var entity = CreateExistingCertificateEntity();
        entity.Password = null;

        var dto = _mapper.Map<CertificateDto>(entity);

        dto.PasswordHasValue.ShouldBeFalse();
    }

    // === PFX Without Password ===

    [Fact]
    public async Task CreateCertificateAsync_PfxWithoutPassword_ParsesSuccessfully()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=No Password", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(365));
        var pfxBytes = cert.Export(X509ContentType.Pfx, (string)null);

        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(MakeCreateCommand(pfxBytes, null), CancellationToken.None);

        @event.Data.Thumbprint.ShouldBe(cert.Thumbprint);
        @event.Data.CertificateDataFormat.ShouldBe(CertificateDataFormat.Pkcs12);
    }

    // === CreateCertificateAsync — Generate Self-Signed Mode (no CertificateData) ===

    [Theory]
    [InlineData(CertificateKeyType.RSA2048, "sha256RSA")]
    [InlineData(CertificateKeyType.RSA4096, "sha256RSA")]
    public async Task GenerateSelfSigned_Rsa_ProducesCorrectAlgorithm(CertificateKeyType keyType, string expectedAlgorithmFragment)
    {
        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(
            MakeGenerateCommand(keyType: keyType), CancellationToken.None);

        @event.Data.SignatureAlgorithmName.ShouldContain(expectedAlgorithmFragment, Case.Insensitive);
        @event.Data.HasPrivateKey.ShouldBeTrue();
    }

    [Theory]
    [InlineData(CertificateKeyType.NistP256)]
    [InlineData(CertificateKeyType.NistP384)]
    [InlineData(CertificateKeyType.NistP521)]
    public async Task GenerateSelfSigned_Ecdsa_ProducesEcdsaCert(CertificateKeyType keyType)
    {
        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(
            MakeGenerateCommand(keyType: keyType), CancellationToken.None);

        @event.Data.SignatureAlgorithmName.ShouldNotBeNullOrEmpty();
        @event.Data.HasPrivateKey.ShouldBeTrue();
        @event.Data.CertificateDataFormat.ShouldBe(CertificateDataFormat.Pkcs12);
    }

    [Fact]
    public async Task GenerateSelfSigned_NameAndCommonNameAreSeparate()
    {
        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(
            MakeGenerateCommand(name: "My Display Name", commonName: "my-app.example.com"), CancellationToken.None);

        @event.Data.Name.ShouldBe("My Display Name");
        @event.Data.SubjectCommonName.ShouldBe("my-app.example.com");
    }

    [Fact]
    public async Task GenerateSelfSigned_CommonNameNull_FallsBackToName()
    {
        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(
            MakeGenerateCommand(name: "fallback.example.com", commonName: null), CancellationToken.None);

        @event.Data.Name.ShouldBe("fallback.example.com");
        @event.Data.SubjectCommonName.ShouldBe("fallback.example.com");
    }

    [Fact]
    public async Task GenerateSelfSigned_IsSelfSigned()
    {
        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(
            MakeGenerateCommand(), CancellationToken.None);

        @event.Data.SelfSigned.ShouldBeTrue();
        @event.Data.IssuerDistinguishedName.ShouldBe(@event.Data.SubjectDistinguishedName);
    }

    [Fact]
    public async Task GenerateSelfSigned_RespectsValidityDays()
    {
        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(
            MakeGenerateCommand(validityDays: 730), CancellationToken.None);

        var expectedNotAfter = DateTimeOffset.UtcNow.AddDays(730);

        @event.Data.NotAfter.ShouldBeGreaterThan(expectedNotAfter.AddHours(-1));
        @event.Data.NotAfter.ShouldBeLessThan(expectedNotAfter.AddHours(1));
    }

    [Fact]
    public async Task GenerateSelfSigned_WithSans_IncludesSubjectAlternativeNames()
    {
        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(
            MakeGenerateCommand(sans: new List<string> { "example.com", "*.example.com" }),
            CancellationToken.None);

        @event.Data.SubjectAlternativeNames.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task GenerateSelfSigned_WithoutSans_EmptySubjectAlternativeNames()
    {
        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(
            MakeGenerateCommand(sans: null), CancellationToken.None);

        @event.Data.SubjectAlternativeNames.ShouldBeEmpty();
    }

    [Fact]
    public async Task GenerateSelfSigned_SetsEnvironmentIds()
    {
        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(
            MakeGenerateCommand(environmentIds: new List<int> { 1, 3 }), CancellationToken.None);

        @event.Data.EnvironmentIds.ShouldBe(new List<int> { 1, 3 });
    }

    [Fact]
    public async Task GenerateSelfSigned_PasswordHasValueIsTrue()
    {
        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(
            MakeGenerateCommand(), CancellationToken.None);

        @event.Data.PasswordHasValue.ShouldBeTrue();
    }

    [Fact]
    public async Task GenerateSelfSigned_CallsAddOnDataProvider()
    {
        SetupAddCapture();

        await _service.CreateCertificateAsync(MakeGenerateCommand(), CancellationToken.None);

        _dataProvider.Verify(
            p => p.AddCertificateAsync(It.IsAny<Certificate>(), true, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task GenerateSelfSigned_ThumbprintIsNotEmpty()
    {
        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(
            MakeGenerateCommand(), CancellationToken.None);

        @event.Data.Thumbprint.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task GenerateSelfSigned_VersionIs3()
    {
        SetupAddCapture();

        var @event = await _service.CreateCertificateAsync(
            MakeGenerateCommand(), CancellationToken.None);

        @event.Data.Version.ShouldBe(3);
    }

    // === Helpers ===

    private static CreateCertificateCommand MakeGenerateCommand(
        string name = "Test Self-Signed",
        string commonName = null,
        int validityDays = 365,
        CertificateKeyType keyType = CertificateKeyType.RSA2048,
        List<string> sans = null,
        List<int> environmentIds = null)
    {
        return new CreateCertificateCommand
        {
            Name = name,
            CommonName = commonName,
            ValidityDays = validityDays,
            KeyType = keyType,
            SubjectAlternativeNames = sans,
            Notes = "Generated test cert",
            EnvironmentIds = environmentIds,
            SpaceId = 1
        };
    }

    private CreateCertificateCommand MakeCreateCommand(
        byte[] certBytes,
        string password,
        string name = "Test Certificate",
        string notes = "Test notes")
    {
        return new CreateCertificateCommand
        {
            Name = name,
            Notes = notes,
            CertificateData = Convert.ToBase64String(certBytes),
            Password = password,
            SpaceId = 1,
            EnvironmentIds = new List<int>()
        };
    }

    private void SetupAddCapture()
    {
        _dataProvider.Setup(p => p.AddCertificateAsync(It.IsAny<Certificate>(), true, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
    }

    private static Certificate CreateExistingCertificateEntity(
        int id = 1,
        string name = "Existing Cert")
    {
        return new Certificate
        {
            Id = id,
            SpaceId = 1,
            Name = name,
            Notes = "Some notes",
            CertificateData = "base64data",
            Password = "password",
            CertificateDataFormat = CertificateDataFormat.Pkcs12,
            Thumbprint = "AABBCCDD",
            SubjectDistinguishedName = "CN=Original CN",
            SubjectCommonName = "Original CN",
            IssuerDistinguishedName = "CN=Original CN",
            IssuerCommonName = "Original CN",
            SelfSigned = true,
            NotAfter = DateTimeOffset.UtcNow.AddDays(365),
            NotBefore = DateTimeOffset.UtcNow.AddDays(-1),
            HasPrivateKey = true,
            Version = 3,
            SerialNumber = "0123456789",
            SignatureAlgorithmName = "sha256RSA",
            SubjectAlternativeNames = null,
            EnvironmentIds = null,
            LastModifiedDate = DateTimeOffset.UtcNow.AddDays(-10)
        };
    }
}
