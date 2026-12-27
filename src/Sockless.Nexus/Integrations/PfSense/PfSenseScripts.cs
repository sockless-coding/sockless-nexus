using System.Text;
using System.Text.Json;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;

namespace Sockless.Nexus.Integrations.PfSense;

/// <summary>
/// Runs the PHP scripts next to this file on pfSense. The command never changes. The script comes first on standard input, in
/// base64 on one line, and then the values as JSON on the next. So no value is ever part of a command or a script.
/// </summary>
public static class PfSenseScripts
{
    private const string Command =
        "/bin/sh -c 'if [ \"$(id -u)\" -eq 0 ]; then exec /usr/local/bin/php -r \"$0\"; else exec /usr/local/bin/sudo -n /usr/local/bin/php -r \"$0\"; fi' 'eval(base64_decode(fgets(STDIN)));'";

    private const string Start = "<<<NEXUS", End = "NEXUS>>>";

    /// <summary>Marks, because pfSense may print warnings of its own around the answer.</summary>
    private const string Prelude = "function nexus_answer($a) { echo \"\\n" + Start + "\" . json_encode($a, JSON_INVALID_UTF8_SUBSTITUTE) . \"" + End + "\\n\"; exit; }\n$input = json_decode((string)fgets(STDIN), true) ?: [];\n";

    public static async Task<JsonElement> RunAsync(PinnedSsh ssh, string script, object? input, CancellationToken ct)
    {
        await using var file = typeof(PfSenseScripts).Assembly.GetManifestResourceStream($"Sockless.Nexus.Integrations.PfSense.{script}.php") ?? throw new InvalidOperationException($"There is no script {script}.");
        using var reader = new StreamReader(file);
        var code = Convert.ToBase64String(Encoding.UTF8.GetBytes(Prelude + await reader.ReadToEndAsync(ct)));
        var (output, error, exit) = await ssh.RunAsync(Command, $"{code}\n{JsonSerializer.Serialize(input ?? new { })}\n", ct);

        var (start, end) = (output.IndexOf(Start, StringComparison.Ordinal), output.LastIndexOf(End, StringComparison.Ordinal));
        if (start < 0 || end < start)
            throw new SourceException((exit, error) switch
            {
                (127, _) => "The sudo package is not installed on it, and this user is not root.",
                (_, var e) when e.Contains("sudo", StringComparison.Ordinal) => "sudo doesn't let this user run /usr/local/bin/php without a password.",
                _ => $"The script did not finish (exit code {exit}). Is this pfSense?",
            });
        var answer = JsonSerializer.Deserialize<JsonElement>(output.AsSpan(start + Start.Length, end - start - Start.Length));
        return answer.Text("error") is { } problem ? throw new SourceException(problem) : answer;
    }
}
