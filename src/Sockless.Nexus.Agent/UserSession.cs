using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Sockless.Nexus.Agent;

/// <summary>
/// Runs a fixed script as a user who is signed in to Windows, in their session, without a window and without the rights of an
/// administrator. What comes back can be anything that this user wants, so it is never trusted more than they are.
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class UserSession
{
    private const int MaxOutput = 4 * 1024 * 1024;
    private const uint NoWindow = 0x08000000, UnicodeEnvironment = 0x400, UseHandles = 0x100, StillRunning = 258;
    private static readonly TimeSpan LastWords = TimeSpan.FromSeconds(5);

    /// <param name="input">Data, for its standard input.</param>
    /// <param name="patience">After this nobody waits for it any more. It is not stopped: it may be in the middle of an installation.</param>
    /// <exception cref="AgentException">It couldn't be started, or didn't end.</exception>
    public static ToolResult Run(string sid, string script, string input, TimeSpan patience, Action<string>? say)
    {
        using var token = TokenOf(sid) ?? throw new AgentException("This user is not signed in now.");
        return RunAs(token, script, input, patience, say);
    }

    /// <summary>Only SYSTEM may ask for this. For an administrator, Windows gives the token without those rights, unless that protection is off.</summary>
    private static SafeAccessTokenHandle? TokenOf(string sid)
    {
        if (!WTSEnumerateSessions(0, 0, 1, out var list, out var count))
            throw new AgentException($"Windows didn't say who is signed in: {new Win32Exception().Message}");
        try
        {
            for (var i = 0; i < count; i++)
            {
                if (!WTSQueryUserToken(Marshal.PtrToStructure<Session>(list + i * Marshal.SizeOf<Session>()).Id, out var token))
                    continue; // nobody is signed in there
                using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
                    if (identity.User?.Value == sid)
                        return token;
                token.Dispose();
            }
            return null;
        }
        finally
        {
            WTSFreeMemory(list);
        }
    }

    internal static ToolResult RunAs(SafeAccessTokenHandle token, string script, string input, TimeSpan patience, Action<string>? say)
    {
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
            if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                throw new AgentException("Everything that this user starts has the rights of an administrator, so nothing is started for them.");
        if (!CreateEnvironmentBlock(out var environment, token, false))
            throw new AgentException($"The settings of this user could not be read: {new Win32Exception().Message}");
        using var toIt = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        using var output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        using var error = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        ProcessInformation started;
        try
        {
            var powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            var command = $"\"{powershell}\" -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {Convert.ToBase64String(Encoding.Unicode.GetBytes(script))}\0".ToCharArray();
            var desktop = Marshal.StringToHGlobalUni(@"winsta0\default");
            try
            {
                var start = new StartupInfo
                {
                    Size = Marshal.SizeOf<StartupInfo>(), Desktop = desktop, Flags = UseHandles,
                    Input = toIt.ClientSafePipeHandle.DangerousGetHandle(), Output = output.ClientSafePipeHandle.DangerousGetHandle(), Error = error.ClientSafePipeHandle.DangerousGetHandle(),
                };
                if (!CreateProcessAsUser(token, powershell, command, 0, 0, true, NoWindow | UnicodeEnvironment, environment, Environment.SystemDirectory, in start, out started))
                    throw new AgentException($"Nothing could be started for this user: {new Win32Exception().Message}");
            }
            finally
            {
                Marshal.FreeHGlobal(desktop);
            }
        }
        finally
        {
            DestroyEnvironmentBlock(environment);
        }
        CloseHandle(started.Thread);
        using var process = new SafeProcessHandle(started.Process, ownsHandle: true);
        toIt.DisposeLocalCopyOfClientHandle();
        output.DisposeLocalCopyOfClientHandle();
        error.DisposeLocalCopyOfClientHandle();

        var said = new StringBuilder();
        var reading = Task.WhenAll(ReadAsync(output, said, say), ReadAsync(error, said, say));
        try
        {
            using var writer = new StreamWriter(toIt, new UTF8Encoding(false));
            writer.Write(input);
        }
        catch (IOException)
        {
            // It ended already. Its code says how.
        }
        if (WaitForSingleObject(process, (uint)patience.TotalMilliseconds) == StillRunning)
            throw new AgentException($"It didn't end within {patience.TotalMinutes:0} minutes, and may still go on.");
        // What it started may live on, such as the new version of a program, and keep the pipes open.
        try
        {
            reading.Wait(LastWords);
        }
        catch (AggregateException)
        {
            // Then what came before that has to do.
        }
        string text;
        lock (said)
            text = said.ToString();
        return GetExitCodeProcess(process, out var code) ? new(unchecked((int)code), text, "") : throw new AgentException("Windows didn't say how it ended.");
    }

    private static async Task ReadAsync(Stream stream, StringBuilder said, Action<string>? say)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (await reader.ReadLineAsync() is { } line)
            lock (said)
            {
                if (said.Length + line.Length > MaxOutput)
                    return;
                said.Append(line).Append('\n');
                // A program that draws its progress goes back to the start of the line, and winget draws it with blocks.
                if (say is not null && line[(line.LastIndexOf('\r') + 1)..].Trim() is { Length: > 1 } last && !last.AsSpan().ContainsAnyInRange('\u2580', '\u259F'))
                    say(last);
            }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Session
    {
        public int Id;
        public nint Name;
        public int State;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, CharactersWide, CharactersHigh, Fill;
        public uint Flags;
        public short ShowWindow, ReservedSize;
        public nint ReservedData, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint Process, Thread;
        public int ProcessId, ThreadId;
    }

    [LibraryImport("wtsapi32.dll", EntryPoint = "WTSEnumerateSessionsW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSEnumerateSessions(nint server, int reserved, int version, out nint sessions, out int count);

    [LibraryImport("wtsapi32.dll")]
    private static partial void WTSFreeMemory(nint memory);

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSQueryUserToken(int session, out SafeAccessTokenHandle token);

    [LibraryImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateEnvironmentBlock(out nint environment, SafeAccessTokenHandle token, [MarshalAs(UnmanagedType.Bool)] bool inherit);

    [LibraryImport("userenv.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyEnvironmentBlock(nint environment);

    [LibraryImport("advapi32.dll", EntryPoint = "CreateProcessAsUserW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcessAsUser(SafeAccessTokenHandle token, string program, [In, Out] char[] command, nint processSecurity, nint threadSecurity,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, nint environment, string folder, in StartupInfo start, out ProcessInformation started);

    [LibraryImport("kernel32.dll")]
    private static partial uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetExitCodeProcess(SafeProcessHandle process, out uint code);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
