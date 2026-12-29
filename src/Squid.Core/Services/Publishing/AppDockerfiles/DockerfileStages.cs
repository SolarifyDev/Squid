using System.Globalization;
using System.Text.RegularExpressions;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.AppDockerfiles;

/// <summary>The images a Dockerfile makes one after another, and what the last one, which runs, has from those it starts from.</summary>
internal sealed class DockerfileStages
{
    private const string ImageWithVersion = "Name an image with a version, such as node:24-alpine, or an earlier stage.";

    private static readonly Regex TcpPort = new(@"^(?<port>\d{1,5})(-\d{1,5})?(/tcp)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex NoCommand = new(@"^\[\s*\]\z", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private readonly List<Stage> _stages = [];
    private readonly List<AppDockerfileProblem> _problems = [];

    private sealed record Stage(string Name, string Image, Stage From, int Line)
    {
        public List<DockerfileInstruction> Instructions { get; } = [];
    }

    private DockerfileStages() { }

    public IReadOnlyList<AppDockerfileProblem> Problems => _problems;

    public IReadOnlyList<int> Ports { get; private set; } = [];

    /// <summary>Whether the last stage, or one it starts from, says how the app starts.</summary>
    public bool HasCommand { get; private set; }

    public static DockerfileStages Of(IReadOnlyList<DockerfileInstruction> instructions)
    {
        var stages = new DockerfileStages();

        foreach (var instruction in instructions) stages.Add(instruction);

        stages.LookAtTheLast();

        return stages;
    }

    private void Add(DockerfileInstruction instruction)
    {
        if (instruction.Name == "FROM") Begin(instruction);
        else if (_stages.Count > 0) _stages[^1].Instructions.Add(instruction);
        else if (instruction.Name != "ARG") Refuse(instruction.Line, "The instruction stands before the first FROM.", "Begin with FROM and an image. Only ARG may stand before it.");

        if (instruction.Name != "COPY") return;

        foreach (var from in instruction.Flags.Where(f => f.StartsWith("--from", StringComparison.Ordinal)))
            if (!IsEarlierStage(from["--from".Length..].TrimStart('=')) && !ImageReference.NamesAVersion(from["--from".Length..].TrimStart('='))) Refuse(instruction.Line, "COPY --from does not name an earlier stage, or an image with its version.", ImageWithVersion);
    }

    private void Begin(DockerfileInstruction from)
    {
        var words = from.Arguments.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var isWritten = words.Length == 1 || (words.Length == 3 && words[1].Equals("AS", StringComparison.OrdinalIgnoreCase) && AppDockerfileRules.StageName.IsMatch(words[2]) && !words[2].Equals(ImageReference.Nothing, StringComparison.OrdinalIgnoreCase));

        if (!isWritten) Refuse(from.Line, "FROM is not written as Docker expects it.", "Write FROM image:version, or FROM image:version AS name.");

        var image = words.FirstOrDefault() ?? string.Empty;
        var stage = Find(image);

        if (isWritten && stage == null && image != ImageReference.Nothing && !ImageReference.NamesAVersion(image)) Refuse(from.Line, "FROM does not say which version of the image is meant.", ImageWithVersion);

        _stages.Add(new Stage(words.Length == 3 ? words[2] : null, image, stage, from.Line));
    }

    // COPY names the stages before its own; its own is the last one so far. Docker counts them from 0.
    private bool IsEarlierStage(string name)
    {
        if (_stages.Count == 0) return false;

        return _stages[..^1].Any(s => name.Equals(s.Name, StringComparison.OrdinalIgnoreCase)) || (int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number < _stages.Count - 1);
    }

    private Stage Find(string name) => _stages.LastOrDefault(s => name.Equals(s.Name, StringComparison.OrdinalIgnoreCase));

    private void LookAtTheLast()
    {
        if (_stages.Count == 0)
        {
            Refuse(null, "The Dockerfile has no FROM.", "Begin with FROM and an image.");
            return;
        }

        var chain = new List<Stage>();

        for (var stage = _stages[^1]; stage != null; stage = stage.From) chain.Insert(0, stage);

        var instructions = chain.SelectMany(s => s.Instructions).ToList();

        Ports = instructions.Where(i => i.Name == "EXPOSE").SelectMany(PortsOf).Distinct().ToList();
        HasCommand = instructions.Any(i => i.Name is "CMD" or "ENTRYPOINT" && i.Arguments.Length > 0 && !NoCommand.IsMatch(i.Arguments));

        if (!HasCommand && chain[0].Image == ImageReference.Nothing) Refuse(_stages[^1].Line, "Nothing says how the app starts.", "Add CMD with the command that starts it.");
    }

    private static IEnumerable<int> PortsOf(DockerfileInstruction expose)
    {
        return expose.Arguments.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).Select(a => TcpPort.Match(a)).Where(m => m.Success).Select(m => int.Parse(m.Groups["port"].Value, CultureInfo.InvariantCulture)).Where(p => p is >= 1 and <= 65535);
    }

    private void Refuse(int? line, string problem, string instead) => _problems.Add(new AppDockerfileProblem(line, problem, instead));
}
