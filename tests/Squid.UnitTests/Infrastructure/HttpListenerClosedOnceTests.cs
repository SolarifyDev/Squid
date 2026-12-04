using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Squid.UnitTests.Infrastructure;

/// <summary>
/// On Linux, .NET's managed HttpListener releases its port in both Stop() and Close(); a Close() after Stop() therefore binds the port again just to
/// release it, and throws "Address already in use" when another test took the port in between (seen on CI in RecordingFeedServer.Dispose). Even when
/// the exception is swallowed, the brief re-bind can make a parallel test that just picked that port fail to start. Close() alone stops the listener
/// and ends a pending GetContextAsync, so a listener must be closed once, never stopped and then closed.
/// </summary>
public class HttpListenerClosedOnceTests
{
    private static readonly Regex Stopped = new(@"(?<![\w.])(\w+)\??\.Stop\(\)", RegexOptions.Compiled);

    [Fact]
    public void NoFileThatUsesHttpListener_StopsAndThenClosesTheSameListener()
    {
        var root = FindRepositoryRoot();

        var offenders = new[] { "src", "tests" }.SelectMany(d => Directory.EnumerateFiles(Path.Combine(root, d), "*.cs", SearchOption.AllDirectories)).Where(f => !IsBuildOutput(f) && Path.GetFileName(f) != $"{nameof(HttpListenerClosedOnceTests)}.cs").Select(f => (File: f, Text: File.ReadAllText(f))).Where(x => x.Text.Contains("HttpListener")).SelectMany(x => StoppedAndClosed(x.Text).Select(v => $"{Path.GetRelativePath(root, x.File)}: {v}")).ToList();

        offenders.ShouldBeEmpty("call Close() once instead of Stop() then Close(): on Linux the second call re-binds the port and throws 'Address already in use' when another test took it");
    }

    [Theory]
    [InlineData("_listener.Stop();\n_listener.Close();", true)]
    [InlineData("try { _listener.Stop(); _listener.Close(); } catch { }", true)]
    [InlineData("_httpListener?.Stop(); _httpListener?.Close();", true)]
    [InlineData("_listener.Close();", false)]
    [InlineData("listener.Stop();\n_listener.Close();", false)]   // a probe TcpListener named listener next to the HttpListener field
    [InlineData("_listener.Stop();", false)]
    public void Detector_FlagsOnlyTheSameListenerStoppedAndClosed(string text, bool flagged)
    {
        StoppedAndClosed(text).Any().ShouldBe(flagged);
    }

    private static IEnumerable<string> StoppedAndClosed(string text) => Stopped.Matches(text).Select(m => m.Groups[1].Value).Distinct().Where(v => Regex.IsMatch(text, @"(?<![\w.])" + Regex.Escape(v) + @"\??\.Close\(\)"));

    private static bool IsBuildOutput(string path) => path.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj");

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);

        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Squid.sln"))) dir = dir.Parent;

        return dir?.FullName ?? throw new InvalidOperationException($"Squid.sln not found above {AppContext.BaseDirectory}");
    }
}
