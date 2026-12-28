using System.Diagnostics;
using System.Text;

namespace Sockless.Nexus.Agent;

internal sealed record ToolResult(int Code, string Output, string Error);

/// <summary>
/// Starts a program of the system. Never through a shell: each argument arrives as it is, and whoever adds one checked first that it
/// can't be taken for an option.
/// </summary>
internal static class Tool
{
    public delegate ToolResult Runner(string program, params string[] arguments);

    public static ToolResult Run(string program, params string[] arguments) => RunWith(null, program, arguments);

    /// <param name="input">Data, for its standard input.</param>
    public static ToolResult RunWith(string? input, string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program, arguments)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        if (!OperatingSystem.IsWindows())
        {
            // The same words on every machine, and no questions.
            (start.Environment["LC_ALL"], start.Environment["DEBIAN_FRONTEND"], start.Environment["APT_LISTCHANGES_FRONTEND"]) = ("C.UTF-8", "noninteractive", "none");
            start.Environment["PATH"] = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";
        }
        try
        {
            using var process = Process.Start(start)!;
            // Both at once: a program stops when nobody reads what it says.
            var (output, error) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
            using (var writer = process.StandardInput)
                writer.Write(input);
            process.WaitForExit();
            return new(process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException)
        {
            return new(-1, "", e.Message);
        }
    }

    /// <summary>The last thing that a failed program said, for people.</summary>
    public static string Reason(this ToolResult result) =>
        (result.Error + "\n" + result.Output).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) is var lines
        && (Array.Find(lines, l => l.StartsWith("E:", StringComparison.Ordinal)) ?? result.Error.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? lines.LastOrDefault()) is { } reason
            ? reason.Length > 180 ? reason[..180] : reason : $"code {result.Code}";
}
