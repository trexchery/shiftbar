// A made-up home that may start real programs (git, bash): what `check`, the snapshot and the line need.
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap.Tests;

internal sealed class RealHome : IDisposable
{
    public TestHome Home { get; }
    /// <summary>The checks' folder (SHIFTBAR_CHECKS), with forward slashes so a shell can use it.</summary>
    public string Checks { get; }

    public RealHome()
    {
        Home = new TestHome(fixedClock: false);
        Checks = Paths.Join(Home.Root, "checks");
        Home.World.Processes = new RealProcesses();
        foreach (var (k, v) in Variables(Home.Root)) Home.World.Env[k] = v;
        if (!OperatingSystem.IsWindows()) // `python` is not a command everywhere
        {
            var python = Path.Combine(Home.Root, "bin", "python");
            File.WriteAllText(python, $"#!/bin/sh\nexec '{Python.Exe}' \"$@\"\n");
            File.SetUnixFileMode(python, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        // nothing of these tests may reach the local network
        var line = Home.World.Local<LinkHooks>();
        line.Callers = LoopbackCallers;
        line.Addresses = () => [];
        line.ComputerName = () => "Test computer";
        line.Listen = IPAddress.Loopback;
    }

    /// <summary>What the engine needs on top of a made-up home to start real programs.</summary>
    public static Dictionary<string, string> Variables(string root)
    {
        var variables = new Dictionary<string, string>
        {
            ["PYTHONDONTWRITEBYTECODE"] = "1", // a Mac's own Python keeps its bytecode in the home
            ["SHIFTBAR_CHECKS"] = Paths.Join(root, "checks").Replace('\\', '/'),
            ["PATH"] = Path.Combine(root, "bin") + Path.PathSeparator + Path.GetDirectoryName(Python.Exe) + Path.PathSeparator + Guard.OriginalEnv.GetValueOrDefault("PATH", ""),
        };
        foreach (var name in new[] { "SystemRoot", "SystemDrive", "windir", "COMSPEC", "ProgramFiles", "ProgramFiles(x86)", "NUMBER_OF_PROCESSORS" })
            if (Guard.OriginalEnv.TryGetValue(name, out var value)) variables[name] = value;
        return variables;
    }

    public static List<Socket> LoopbackCallers()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return [socket];
    }

    public static int FreePort(SocketType kind = SocketType.Stream)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, kind, kind == SocketType.Stream ? ProtocolType.Tcp : ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    public string Folder(params string[] parts)
    {
        var folder = Paths.Join(Home.Root, parts);
        Directory.CreateDirectory(folder);
        return folder;
    }

    public static string Git(string folder, params string[] args)
    {
        var spec = new ProcessSpec("git", ["-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "core.autocrlf=false", .. args]) { Cwd = folder, TimeoutS = 60 };
        var done = Sys.World.Processes.Run(spec);
        Assert.True(done.ExitCode == 0, $"git {string.Join(' ', args)}: {done.Stderr}");
        return done.Stdout;
    }

    public static void Put(string folder, string name, string text)
    {
        var path = Paths.Join(folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(false));
    }

    /// <summary>The built cswap program, or null: `dotnet build Cswap.Cli` makes it.</summary>
    public static List<string>? Program()
    {
        var cli = Path.Combine(Repository.Folder, "dock", "Cswap.Cli", "bin");
        var found = Directory.Exists(cli)
            ? Directory.GetFiles(cli, "cswap.dll", SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
            : null;
        if (found is null) return null;
        var dotnet = Environment.ProcessPath is { } own && Path.GetFileNameWithoutExtension(own) == "dotnet" ? own : "dotnet";
        return [dotnet.Replace('\\', '/'), found.Replace('\\', '/')];
    }

    public void Dispose() => Home.Dispose();
}
