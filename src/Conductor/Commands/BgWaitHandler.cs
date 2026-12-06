using System.Globalization;

using Conductor.Core;
using Conductor.Core.Store;
using Conductor.Models;
using Spectre.Console;

namespace Conductor.Commands;

/// <summary>Harness audit 2026-12-06 (F6): blocks until a tracked background child exits, so a
/// session waits inside ONE tool call instead of hand-writing a status loop — and never by ending
/// its turn, which in <c>claude -p</c> ends the process. Bounded below the agent CLI's own per-call
/// shell timeout (10 minutes): on timeout it says the child is still running and for how long, and
/// the caller calls again. Prints a line a minute while it waits, so the wait is never silent.
/// Exit 0 = the child has exited (read its log for the result), 2 = still running, 1 = nothing to
/// wait for. Public on purpose: MA0045 reports a blocking wait only where it judges the signature
/// could still go async, and a Spectre <c>Command.Execute</c> must return <c>int</c>.</summary>
public static class BgWaitHandler
{
    internal const int MaxTimeoutMinutes = 9;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMinutes(1);

    public static int ExecuteWait(BgCommand.Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var target = settings.PidOrPurpose;
        if (string.IsNullOrWhiteSpace(target))
        {
            AnsiConsole.MarkupLine("[red]Usage: conductor bg wait <pid|purpose> [[--timeout-minutes N]][/]");
            return 1;
        }

        var plan = PlanConfig.Load(settings.ResolvePlanPath());
        if (!File.Exists(plan.RunDbPath))
        {
            AnsiConsole.MarkupLine("[red]No run.db found — nothing to wait for.[/]");
            return 1;
        }

        var timeout = TimeSpan.FromMinutes(Math.Clamp(settings.TimeoutMinutes, 1, MaxTimeoutMinutes));
        var deadline = DateTime.UtcNow + timeout;
        var lastBeat = DateTime.UtcNow;
        while (true)
        {
            var row = FindRow(plan, target);
            if (row is null)
            {
                AnsiConsole.MarkupLine($"[red]No tracked background process '{Markup.Escape(target)}'.[/] See 'conductor bg status'.");
                return 1;
            }
            if (BgLogs.IsAgentRow(row))
            {
                AnsiConsole.MarkupLine($"[red]PID {row.Pid} is an agent session, not a background child; bg wait only waits on children started with 'conductor bg start'.[/]");
                return 1;
            }
            if (row.ExitedUtc is not null || !PidLiveness.LooksAlive(row.Pid, row.StartedUtc))
            {
                AnsiConsole.MarkupLine($"[green]{Markup.Escape(row.Purpose)} (PID {row.Pid}) has exited.[/] Read its result with 'conductor bg logs {row.Pid}'.");
                return 0;
            }

            var now = DateTime.UtcNow;
            if (now >= deadline)
            {
                AnsiConsole.MarkupLine(
                    $"[yellow]{Markup.Escape(row.Purpose)} (PID {row.Pid}) is still running[/] after " +
                    $"{BgStatusHandler.FormatDuration(now - row.StartedUtc)}. Call 'conductor bg wait {row.Pid}' again to keep waiting.");
                return 2;
            }
            if (now - lastBeat >= HeartbeatInterval)
            {
                AnsiConsole.WriteLine($"... {row.Purpose} (PID {row.Pid}) still running, {BgStatusHandler.FormatDuration(now - row.StartedUtc)}");
                lastBeat = now;
            }
            Thread.Sleep(PollInterval);
        }
    }

    /// <summary>The newest tracked row whose PID or purpose label is <paramref name="target"/>. The
    /// store is reopened on every poll so a row the engine updates in between is read fresh.</summary>
    private static PidRow? FindRow(PlanConfig plan, string target)
    {
        using var store = new SqliteRunStore(plan.RunDbPath, Microsoft.Extensions.Logging.Abstractions.NullLogger<SqliteRunStore>.Instance);
        var runId = store.GetLatestRunId(plan.Name);
        if (string.IsNullOrEmpty(runId)) return null;
        return store.GetAllPids(runId)
            .Where(p => string.Equals(p.Purpose, target, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(p.Pid.ToString(CultureInfo.InvariantCulture), target, StringComparison.Ordinal))
            .OrderBy(p => p.StartedUtc)
            .LastOrDefault();
    }
}
