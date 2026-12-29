using System.Text.RegularExpressions;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Agent;

/// <summary>
/// Passes on what the package manager says, about once a second. The work never waits for it, and doesn't fail when it doesn't
/// arrive: an update may restart Nexus itself. What was not sent then follows when Nexus is back.
/// </summary>
internal sealed partial class Progress : IAsyncDisposable
{
    private const int MaxWaiting = 1000;
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(1);

    private readonly Func<List<string>, Task<bool>> _send;
    private readonly List<string> _waiting = [];
    private readonly CancellationTokenSource _done = new();
    private readonly Task _sending;

    /// <param name="send">Says whether there is any use in sending more.</param>
    public Progress(Func<List<string>, Task<bool>> send)
    {
        _send = send;
        _sending = Task.Run(SendAsync);
    }

    public void Say(string line)
    {
        lock (_waiting)
        {
            if (_waiting.Count == MaxWaiting)
                _waiting.RemoveAt(0);
            _waiting.Add(Login().Replace(line, "://"));
        }
    }

    private async Task SendAsync()
    {
        while (true)
        {
            var isLast = _done.IsCancellationRequested;
            try
            {
                while (Next() is { Count: > 0 } lines)
                {
                    if (!await _send(lines))
                        return;
                    lock (_waiting)
                        _waiting.RemoveRange(0, Math.Min(lines.Count, _waiting.Count));
                }
            }
            catch (Exception)
            {
                // Later. Whatever it is, it must not get in the way of the work.
            }
            if (isLast)
                return;
            await Task.Delay(Pause, _done.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private List<string> Next()
    {
        lock (_waiting)
            return [.. _waiting.Take(WorkProgress.MaxLines)];
    }

    /// <summary>Sends what is left.</summary>
    public async ValueTask DisposeAsync()
    {
        await _done.CancelAsync();
        await _sending;
        _done.Dispose();
    }

    /// <summary>A package source can have a name and password in its address.</summary>
    [GeneratedRegex(@"://[^/\s@]+@")]
    private static partial Regex Login();
}
