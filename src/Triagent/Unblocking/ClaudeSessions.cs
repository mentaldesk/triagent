using System.ComponentModel;
using System.Diagnostics;

namespace Triagent.Unblocking;

public static class ClaudeSessions
{
    // Undocumented: the link the Claude app's own session tools give for a session.
    public static string DesktopLink(string sessionId) => $"claude://claude.ai/epitaxy/{Uri.EscapeDataString(sessionId)}";

    public static string ResumeCommand(string cliSessionId) => $"claude --resume {cliSessionId}";

    // Why it couldn't open the session, or null.
    public static string? OpenInDesktop(string sessionId)
    {
        var start = new ProcessStartInfo("open", [DesktopLink(sessionId)])
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        try
        {
            using var process = Process.Start(start);
            return process is null ? "open didn't start" : null;
        }
        catch (Win32Exception e)
        {
            return e.Message;
        }
    }
}
