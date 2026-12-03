using System.Text;
using System.Text.Json;
using Squid.Core.Services.Common;
using Squid.Message.Hardening;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.Core.Services.DeploymentExecution.Script;

public static class ScriptExecutionHelper
{
    /// <summary>Receiver-unaware form: the envelope follows the enforcement mode alone (V1 unless Strict).</summary>
    public static (byte[] VariableJson, byte[] SensitiveVariableJson, string Password) CreateVariableFileContents(List<VariableDto> variables)
        => CreateVariableFileContents(variables, null);

    /// <summary>Receiver-aware form: <paramref name="format"/> is the decision from <see cref="SensitiveVariableFormatPolicy"/>; null defers to the enforcement mode.</summary>
    public static (byte[] VariableJson, byte[] SensitiveVariableJson, string Password) CreateVariableFileContents(List<VariableDto> variables, SensitiveVariableFormat? format)
    {
        if (variables == null || variables.Count == 0)
        {
            var emptyBytes = Encoding.UTF8.GetBytes("{}");
            return (emptyBytes, emptyBytes, string.Empty);
        }

        var nonSensitiveVariables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var sensitiveVariables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var variable in variables)
        {
            if (variable == null || string.IsNullOrWhiteSpace(variable.Name))
                continue;

            var value = variable.Value ?? string.Empty;

            if (variable.IsSensitive)
                sensitiveVariables[variable.Name] = value;
            else
                nonSensitiveVariables[variable.Name] = value;
        }

        var variableJson = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(nonSensitiveVariables));

        var password = string.Empty;
        byte[] sensitiveBytes;

        if (sensitiveVariables.Count > 0)
        {
            password = Guid.NewGuid().ToString("N");

            var sensitiveJson = JsonSerializer.Serialize(sensitiveVariables);
            var encryption = new SquidVariableEncryption(password);
            sensitiveBytes = format.HasValue ? encryption.Encrypt(sensitiveJson, format.Value) : encryption.Encrypt(sensitiveJson);
        }
        else
        {
            sensitiveBytes = Encoding.UTF8.GetBytes("{}");
        }

        return (variableJson, sensitiveBytes, password);
    }
}
