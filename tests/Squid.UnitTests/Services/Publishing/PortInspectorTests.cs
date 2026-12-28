using Squid.Core.Services.Publishing;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>Whether a project names the variable PORT, over real archives.</summary>
public class PortInspectorTests
{
    [Theory]
    [InlineData("Dockerfile", "FROM x\nENV PORT=3000\n")]
    [InlineData("Dockerfile", "FROM x\r\nenv PORT 3000\r\n")]
    [InlineData("Dockerfile", "FROM x\nENV A=b \\\n    PORT=3000\n")]
    [InlineData("Dockerfile", "FROM x\nCMD serve --port $PORT")]
    [InlineData("api/Dockerfile", "FROM x\nCMD serve --port ${PORT:-3000}\n")]
    [InlineData("Procfile", "web: gunicorn app --bind 0.0.0.0:$PORT\n")]
    [InlineData("package.json", """{ "scripts": { "start": "next start -p ${PORT:-3000}" } }""")]
    [InlineData(".env.example", "PORT=3000\n")]
    [InlineData("app.json", """{ "env": { "PORT": { "value": "3000" } } }""")]
    [InlineData("compose.yaml", "services:\n  web:\n    build: .\n    environment:\n      PORT: 3000\n")]
    public async Task AProjectThatNamesIt_IsTold(string file, string text) => (await NamedAsync(file, text)).ShouldBeTrue();

    [Theory]
    [InlineData("Dockerfile", "FROM x\nEXPOSE 3000\n")]
    [InlineData("Dockerfile", "FROM x\n  # ENV PORT=3000\n")]
    [InlineData("Dockerfile", "FROM x\nENV API_PORT=3000 PORTAL=x\nCMD serve $PORTAL $API_PORT\n")]
    [InlineData("Dockerfile", "FROM x\nRUN echo PORT of call\n")]
    [InlineData("package.json", """{ "scripts": { "start": "next start -p 3000" } }""")]
    [InlineData(".env.example", "HTTP_PORT=3000\nport=1\n")]
    [InlineData("compose.yaml", "services:\n  web:\n    build: .\n    ports: [\"${PORT:-8080}:80\"]\n")]
    [InlineData("compose.yaml", "services:\n  mail:\n    image: mail\n    environment:\n      PORT: 25\n")]
    [InlineData("readme.txt", "Set PORT=3000\n")]
    public async Task AnyOther_IsNot(string file, string text) => (await NamedAsync(file, text)).ShouldBeFalse();

    private static async Task<bool> NamedAsync(string file, string text) => (await Inspect.ZipAsync((file, text), ("readme.md", ""))).Is(PackageFactKeys.PortNamed);
}
