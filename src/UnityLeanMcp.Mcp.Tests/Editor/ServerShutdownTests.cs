using System;
using System.IO;
using System.Reflection;
using System.Threading;
using UnityLeanMcp;

namespace UnityLeanMcp.Mcp.Tests;

[Trait("Category", "Unit")]
[Collection("CommandGate")]
public sealed class ServerShutdownTests
{
    [Fact]
    public void StopListenerAndWait_StopsListenerBeforeReturningAfterBlockedLoopExits()
    {
        using var loopStarted = new ManualResetEventSlim();
        using var releaseLoop = new ManualResetEventSlim();
        bool listenerStopped = false;
        bool loopExited = false;

        var serverThread = new Thread(() =>
        {
            loopStarted.Set();
            releaseLoop.Wait();
            loopExited = true;
        });
        serverThread.Start();
        loopStarted.Wait();

        ServerThreadShutdown.StopListenerAndWait(serverThread, () =>
        {
            listenerStopped = true;
            releaseLoop.Set();
        });

        Assert.True(listenerStopped);
        Assert.True(loopExited);
        Assert.False(serverThread.IsAlive);
    }

    [Fact]
    public void StopListenerAndWait_PropagatesListenerCloseFailure()
    {
        using var releaseLoop = new ManualResetEventSlim();
        var serverThread = new Thread(releaseLoop.Wait);
        serverThread.Start();

        Assert.Throws<InvalidOperationException>(() =>
            ServerThreadShutdown.StopListenerAndWait(
                serverThread,
                () => throw new InvalidOperationException("listener close failed")));

        releaseLoop.Set();
        serverThread.Join();
    }

    [Fact]
    public void StartServer_PublishesPortFileSynchronously_AndStopServerDeletesEvenDuringReload()
    {
        string previousRoot = UnityLeanMcpPaths.ProjectRoot;
        string tempRoot = Path.Combine(Path.GetTempPath(), "unity_server_port_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(tempRoot, "Temp"));
        UnityLeanMcpPaths.ProjectRoot = tempRoot;

        try
        {
            UnityLeanMcpServer.StopServer();
            Assert.False(File.Exists(UnityLeanMcpPaths.PortFile));

            UnityLeanMcpServer.StartServer();
            Assert.True(UnityLeanMcpServer.IsRunning);
            Assert.True(File.Exists(UnityLeanMcpPaths.PortFile));
            Assert.True(int.TryParse(File.ReadAllText(UnityLeanMcpPaths.PortFile).Trim(), out int port) && port > 0);

            var reloadingField = typeof(UnityLeanMcpServer).GetField("_isReloading", BindingFlags.NonPublic | BindingFlags.Static)!;
            reloadingField.SetValue(null, true);

            UnityLeanMcpServer.StopServer();
            Assert.False(UnityLeanMcpServer.IsRunning);
            Assert.False(File.Exists(UnityLeanMcpPaths.PortFile));
        }
        finally
        {
            UnityLeanMcpServer.StopServer();
            UnityLeanMcpPaths.ProjectRoot = previousRoot;
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }
}
