using System.Diagnostics;

using Conductor.Commands;
using Conductor.Core;
using Conductor.Core.Store;
using Microsoft.Extensions.Logging.Abstractions;

namespace Conductor.Tests;

/// <summary>
/// Harness audit 2026-12-06 (F6): <c>conductor bg wait</c> - a session waits for a background child
/// inside ONE tool call instead of hand-writing a status loop, or ending its turn (which in
/// <c>claude -p</c> ends the process). Driven against a real run.db reached through a repo-local
/// state pointer, so nothing here resolves, or writes, the machine's state catalogue.
/// </summary>
public sealed class BgWaitTests : IDisposable
{
    private const string PlanName = "bgwait";
    private const string RunId = "run-bgwait";
    private readonly string _repo = Path.Combine(Path.GetTempPath(), $"conductor-bgwait-{Guid.NewGuid():N}");
    private readonly string _planPath;
    private readonly SqliteRunStore _store;

    public BgWaitTests()
    {
        Directory.CreateDirectory(_repo);
        File.WriteAllText(Path.Combine(_repo, "T.md"), "## Handoff\nnone.\n");
        _planPath = Path.Combine(_repo, "bgwait.plan.json");
        File.WriteAllText(_planPath, $$"""
            {
              "name": "{{PlanName}}",
              "repo": "{{_repo.Replace("\\", "/")}}",
              "tracker": "T.md",
              "agent": { "command": "e", "args": ["{prompt}"] },
              "stages": [{ "id": "S1", "title": "S1" }]
            }
            """);
        var db = Path.Combine(_repo, "state", "run.db");
        Directory.CreateDirectory(Path.GetDirectoryName(db)!);
        StatePointer.TryWrite(StateHome.PointerPathFor(_repo), db, PlanName);
        _store = new SqliteRunStore(db, NullLogger<SqliteRunStore>.Instance);
        _store.InitializeRun(RunId, PlanName, _repo, "main", EngineStamp.Parse("1.0"));
    }

    public void Dispose()
    {
        _store.Dispose();
        try { TestTemp.DeleteTree(_repo); } catch (IOException) { }
    }

    private BgCommand.Settings Wait(string target, int minutes = 1) =>
        new() { Verb = "wait", PidOrPurpose = target, Plan = _planPath, TimeoutMinutes = minutes };

    [Fact]
    public void AChildAlreadyMarkedExited_ReturnsZeroAtOnce()
    {
        _store.TrackPid(987_654, RunId, "tests", "S1", 1, DateTime.UtcNow.AddMinutes(-3));
        _store.MarkPidExited(987_654, 0);

        var sw = Stopwatch.StartNew();
        Assert.Equal(0, BgWaitHandler.ExecuteWait(Wait("tests")));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"took {sw.Elapsed}");
    }

    [Fact]
    public void ANameNothingTracks_ReturnsOne()
    {
        Assert.Equal(1, BgWaitHandler.ExecuteWait(Wait("nothing-by-this-name")));
    }

    /// <summary>The agent's own row is in the same table. Waiting on it would block the session on
    /// itself for the whole timeout.</summary>
    [Fact]
    public void AnAgentRow_IsRefused_NotWaitedOn()
    {
        _store.TrackPid(Environment.ProcessId, RunId, BgLogs.AgentPurposePrefix + "session#1", "S1", 1, DateTime.UtcNow);

        var sw = Stopwatch.StartNew();
        Assert.Equal(1, BgWaitHandler.ExecuteWait(Wait(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"took {sw.Elapsed}");
    }

    /// <summary>The real thing: a live child, waited on by its purpose label, returns once it exits -
    /// not before, and not at the timeout.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public void ALiveChild_IsWaitedOnUntilItExits()
    {
        using var child = Process.Start(new ProcessStartInfo("ping", "-n 7 127.0.0.1")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        })!;
        _store.TrackPid(child.Id, RunId, "sleeper", "S1", 1, child.StartTime.ToUniversalTime());

        var sw = Stopwatch.StartNew();
        var code = BgWaitHandler.ExecuteWait(Wait("sleeper"));

        Assert.Equal(0, code);
        Assert.True(child.HasExited, "bg wait returned while the child was still running");
        Assert.InRange(sw.Elapsed.TotalSeconds, 3, 45);
    }
}
