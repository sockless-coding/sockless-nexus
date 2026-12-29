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

    public static ToolResult Run(string program, params string[] arguments) => RunWith(new(), program, arguments);

    /// <summary>The same, but passes on each line while the program still runs.</summary>
    public static Runner Telling(Action<string> say) => (program, arguments) => RunWith(new() { Output = say, Error = say }, program, arguments);

    /// <param name="Input">Data, for its standard input.</param>
    /// <param name="Output">Gets each line of the standard output as soon as it is there.</param>
    public sealed record Streams(string? Input = null, Action<string>? Output = null, Action<string>? Error = null);

    public static ToolResult RunWith(Streams streams, string program, params string[] arguments)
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
        else if (WindowsSoftware.PartsOf(program) is { Count: > 0 } parts)
            start.Environment["PATH"] = string.Join(';', [.. parts, Environment.GetEnvironmentVariable("PATH")]);
        try
        {
            using var process = Process.Start(start)!;
            // Both at once: a program stops when nobody reads what it says.
            var (output, error) = (ReadAsync(process.StandardOutput, streams.Output), ReadAsync(process.StandardError, streams.Error));
            using (var writer = process.StandardInput)
                writer.Write(streams.Input);
            process.WaitForExit();
            return new(process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException)
        {
            return new(-1, "", e.Message);
        }
    }

    /// <returns>All of it, exactly as it was written.</returns>
    internal static async Task<string> ReadAsync(TextReader reader, Action<string>? say)
    {
        if (say is null)
            return await reader.ReadToEndAsync();
        var (all, told, buffer) = (new StringBuilder(), 0, new char[4096]);
        while (await reader.ReadAsync(buffer.AsMemory()) is > 0 and var count)
        {
            all.Append(buffer, 0, count);
            var text = all.ToString(told, all.Length - told);
            if (text.LastIndexOf('\n') is >= 0 and var end)
            {
                Tell(text[..end]);
                told += end + 1;
            }
        }
        Tell(all.ToString(told, all.Length - told));
        return all.ToString();

        void Tell(string text)
        {
            foreach (var line in text.Split('\n'))
                // A program that draws its progress goes back to the start of the line. Only what is left at the end counts.
                if (line.TrimEnd('\r', ' ') is var full && full[(full.LastIndexOf('\r') + 1)..].Trim() is { Length: > 1 } last)
                    say(last);
        }
    }

    /// <summary>The last thing that a failed program said, for people.</summary>
    public static string Reason(this ToolResult result) =>
        (result.Error + "\n" + result.Output).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) is var lines
        && (Array.Find(lines, l => l.StartsWith("E:", StringComparison.Ordinal)) ?? result.Error.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? lines.LastOrDefault()) is { } reason
            ? reason.Length > 180 ? reason[..180] : reason : $"code {result.Code}";
}
