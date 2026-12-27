using System.Diagnostics;
using static Shiftbar.Mac.ObjC;

namespace Shiftbar.Mac;

/// Brings the terminal tab an agent runs in to the front: Terminal and iTerm say which tab has which tty, any other app comes
/// forward as a whole. macOS asks once whether Shiftbar may talk to that terminal.
internal static class Terminals
{
    const string Terminal = """
        on run argv
          tell application "Terminal"
            repeat with w in windows
              repeat with t in tabs of w
                if tty of t is item 1 of argv then
                  set selected of t to true
                  set index of w to 1
                  activate
                  return "found"
                end if
              end repeat
            end repeat
          end tell
        end run
        """;
    const string ITerm = """
        on run argv
          tell application id "com.googlecode.iterm2"
            repeat with w in windows
              repeat with t in tabs of w
                repeat with s in sessions of t
                  if tty of s is item 1 of argv then
                    select w
                    select t
                    select s
                    activate
                    return "found"
                  end if
                end repeat
              end repeat
            end repeat
          end tell
        end run
        """;

    /// Takes a moment: not on the main thread, which it asks for what only that may be asked.
    public static async Task<bool> ShowAsync(string? tty, int pid)
    {
        if (!string.IsNullOrEmpty(tty))
        {
            var path = tty.StartsWith("/dev/") ? tty : "/dev/" + tty;
            foreach (var (bundle, script) in new[] { ("com.apple.Terminal", Terminal), ("com.googlecode.iterm2", ITerm) })
            {
                if (!await NS.AskMain(() => Do(Do(Class("NSRunningApplication"), "runningApplicationsWithBundleIdentifier:", NS.Str(bundle)), "count") > 0)) continue;
                if (Said(60, "/usr/bin/osascript", "-e", script, path) == "found") return true;
            }
        }
        for (var i = 0; i < 12 && pid > 1; i++) // up through the shell to the app that shows it
        {
            var at = pid;
            var shown = await NS.AskMain<bool?>(() =>
            {
                var app = Do(Class("NSRunningApplication"), "runningApplicationWithProcessIdentifier:", at);
                return app != 0 && Do(app, "activationPolicy") == 0 ? Is(app, "activateWithOptions:", 2) : null; // a regular app; also over others
            });
            if (shown is { } done) return done;
            if (!int.TryParse(Said(10, "/bin/ps", "-o", "ppid=", "-p", $"{pid}"), out pid)) return false;
        }
        return false;
    }

    static string? Said(int seconds, string file, params string[] args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true })!;
            p.ErrorDataReceived += (_, _) => { };
            p.BeginErrorReadLine();
            var said = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(seconds * 1000)) { p.Kill(); return null; }
            return said.GetAwaiter().GetResult().Trim();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { return null; }
    }
}
