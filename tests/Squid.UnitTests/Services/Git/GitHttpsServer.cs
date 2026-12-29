using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Squid.UnitTests.Services.Git;

/// <summary>
/// A real Git server: Kestrel with a certificate of its own in front of <c>git http-backend</c>. Repositories under <c>private/</c> need user "oauth2" and
/// password <see cref="Token"/>, and an address without <c>.git</c> is redirected to the one with it, as GitLab does.
/// </summary>
public sealed class GitHttpsServer : IAsyncLifetime
{
    public const string Token = "test-token";

    /// <summary>A name no resolver knows; the certificate covers it.</summary>
    public const string PinnedHost = "pinned.test";

    private const string CaVariable = "GIT_SSL_CAINFO";

    private readonly string _previousCa = Environment.GetEnvironmentVariable(CaVariable);
    private WebApplication _app;

    public string Root { get; } = Directory.CreateTempSubdirectory("squid-git-server-").FullName;

    public string Url { get; private set; }

    public string ReceivedAuthorization { get; private set; }

    /// <summary>What <c>private/</c> asks for now, as user:password.</summary>
    public string Accepts { get; set; } = "oauth2:" + Token;

    /// <summary>Answers "not found" instead of "not allowed", as GitHub does for a token that may not read the repository.</summary>
    public bool HidesPrivate { get; set; }

    /// <summary>Runs before a request for <c>private/</c> is answered.</summary>
    public Func<Task> BeforeAnswer { get; set; }

    /// <summary>Every path that was asked for with a credential.</summary>
    public ConcurrentBag<string> AskedWithCredential { get; } = [];

    public async Task InitializeAsync()
    {
        using var certificate = CreateCertificate();

        var builder = WebApplication.CreateSlimBuilder();

        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null))));

        _app = builder.Build();
        _app.Run(HandleAsync);

        await _app.StartAsync();

        var port = new Uri(_app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>().Addresses.First()).Port;

        Url = $"https://localhost:{port}";

        var ca = Path.Combine(Root, "ca.pem");

        await File.WriteAllTextAsync(ca, certificate.ExportCertificatePem());
        Environment.SetEnvironmentVariable(CaVariable, ca);
    }

    public async Task DisposeAsync()
    {
        Environment.SetEnvironmentVariable(CaVariable, _previousCa);

        await _app.DisposeAsync();

        Directory.Delete(Root, recursive: true);
    }

    /// <summary>A repository with one commit of these files on main, served at <c>{Url}/{name}.git</c>.</summary>
    public TestRepository Create(string name, params (string Path, string Content)[] files)
    {
        var repository = new TestRepository(Path.Combine(Root, name + ".git"));

        repository.Commit("first", files);

        return repository;
    }

    /// <summary>A repository made by <see cref="Create"/>, once more.</summary>
    public TestRepository Open(string name) => new(Path.Combine(Root, name + ".git"));

    private async Task HandleAsync(HttpContext context)
    {
        var path = context.Request.Path.Value!;

        if (!path.Contains(".git/"))
        {
            context.Response.Redirect(path.Replace("/info/refs", ".git/info/refs") + context.Request.QueryString, permanent: true);
            return;
        }

        ReceivedAuthorization = context.Request.Headers.Authorization;

        if (!string.IsNullOrEmpty(ReceivedAuthorization)) AskedWithCredential.Add(path);

        if (path.StartsWith("/private/") && BeforeAnswer is { } before) await before();

        if (path.StartsWith("/private/") && ReceivedAuthorization != "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(Accepts)))
        {
            context.Response.StatusCode = HidesPrivate && !string.IsNullOrEmpty(ReceivedAuthorization) ? 404 : 401;
            context.Response.Headers.WWWAuthenticate = "Basic realm=\"git\"";
            return;
        }

        await RunBackendAsync(context, path);
    }

    private async Task RunBackendAsync(HttpContext context, string path)
    {
        var start = new ProcessStartInfo("git", ["http-backend"]) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };

        start.Environment["GIT_PROJECT_ROOT"] = Root;
        start.Environment["GIT_HTTP_EXPORT_ALL"] = "1";
        start.Environment["PATH_INFO"] = path;
        start.Environment["REQUEST_METHOD"] = context.Request.Method;
        start.Environment["QUERY_STRING"] = context.Request.QueryString.Value!.TrimStart('?');
        start.Environment["CONTENT_TYPE"] = context.Request.ContentType ?? "";
        start.Environment["GIT_PROTOCOL"] = context.Request.Headers["Git-Protocol"].ToString();
        start.Environment["HTTP_CONTENT_ENCODING"] = context.Request.Headers.ContentEncoding.ToString();

        using var process = Process.Start(start)!;

        _ = process.StandardError.ReadToEndAsync();

        await context.Request.Body.CopyToAsync(process.StandardInput.BaseStream);
        process.StandardInput.Close();

        var output = process.StandardOutput.BaseStream;

        await foreach (var (key, value) in ReadHeadersAsync(output))
        {
            if (key == "Status") context.Response.StatusCode = int.Parse(value[..3]);
            else context.Response.Headers[key] = value;
        }

        await output.CopyToAsync(context.Response.Body);
    }

    private static async IAsyncEnumerable<(string Key, string Value)> ReadHeadersAsync(Stream stream)
    {
        var line = new StringBuilder();
        var one = new byte[1];

        while (await stream.ReadAsync(one) == 1)
        {
            if (one[0] == '\r') continue;

            if (one[0] != '\n')
            {
                line.Append((char)one[0]);
                continue;
            }

            if (line.Length == 0) yield break;

            var parts = line.ToString().Split(": ", 2);

            line.Clear();

            yield return (parts[0], parts[1]);
        }
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var key = RSA.Create(2048);

        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();

        names.AddDnsName("localhost");
        names.AddDnsName(PinnedHost);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));

        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
    }
}

/// <summary>One server for every class that needs it: Git finds the certificate through a variable of the whole test process.</summary>
[CollectionDefinition(Name)]
public sealed class GitHttpsServerCollection : ICollectionFixture<GitHttpsServer>
{
    public const string Name = "Git HTTPS server";
}

/// <summary>A repository on disk, written with the real Git.</summary>
public sealed class TestRepository
{
    private readonly string _directory;

    public TestRepository(string directory)
    {
        _directory = directory;

        Directory.CreateDirectory(directory);
        Git("init", "--quiet", "--template=");
        Git("symbolic-ref", "HEAD", "refs/heads/main");
    }

    public string Commit(string message, params (string Path, string Content)[] files)
    {
        foreach (var (path, content) in files)
        {
            var file = Path.Combine(_directory, path);

            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, content);
        }

        Git("add", "--all");

        return CommitIndex(message);
    }

    /// <summary>Commits what the index holds, for entries that have no file (a submodule).</summary>
    public string CommitIndex(string message)
    {
        Git("commit", "--quiet", "--allow-empty", "-m", message);

        return Git("rev-parse", "HEAD");
    }

    /// <summary>Adds symbolic links to the last commit's files.</summary>
    public string CommitLinks(params (string Path, string Target)[] links)
    {
        foreach (var (path, target) in links)
        {
            var link = Path.Combine(_directory, path);

            Directory.CreateDirectory(Path.GetDirectoryName(link)!);
            File.CreateSymbolicLink(link, target);
        }

        return Commit("links");
    }

    public string Git(params string[] arguments) => Run(null, arguments);

    public string GitWithInput(string file, params string[] arguments) => Run(file, arguments);

    private string Run(string input, string[] arguments)
    {
        var start = new ProcessStartInfo("git", ["-c", "user.name=Test", "-c", "user.email=test@example.com", "-c", "core.autocrlf=false", "-c", "commit.gpgsign=false", "-c", "tag.gpgsign=false", .. arguments])
        {
            WorkingDirectory = _directory, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };

        using var process = Process.Start(start)!;

        if (input != null) process.StandardInput.BaseStream.Write(File.ReadAllBytes(input));

        process.StandardInput.Close();

        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd().Trim();

        process.WaitForExit();
        process.ExitCode.ShouldBe(0, $"git {string.Join(' ', arguments)}: {error.Result}");

        return output;
    }
}
