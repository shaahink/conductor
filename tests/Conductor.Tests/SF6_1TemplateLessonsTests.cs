using Conductor.Core;
using Conductor.Models;

namespace Conductor.Tests;

/// <summary>
/// SF6.1 — the built-in session and fix templates carry the field lessons. Every assertion here is made
/// against the RENDERED prompt an agent actually receives, not against the source literal, because the
/// tools block is spliced in at render time and the multi-repo rule is conditional on the plan.
/// </summary>
/// <remarks>
/// Each case names the incident that bought it. They are cheap to keep and the failure mode they guard
/// is invisible: a lesson silently dropped from a template costs a whole session before anyone notices.
/// </remarks>
public class SF6_1TemplateLessonsTests
{
    private static PlanConfig Plan() => new()
    {
        Name = "Loom",
        Repo = @"C:\repo",
        Tracker = "LOOM-START.md",
        PlanDoc = "docs/proposal.md",
    };

    private static readonly StageConfig Stage = new() { Id = "L2", Title = "BodyFacts", Sessions = 3 };

    private static string Deliver(PlanConfig? plan = null) => new PromptBuilder(plan ?? Plan()).Deliver(Stage, 5, 2, 6);

    private static string Fix(PlanConfig? plan = null) => new PromptBuilder(plan ?? Plan())
        .Fix(Stage, 5, 2, 6, new PendingFix { FromSession = 4, GateFailures = "### Gate `build` FAILED", ProgressSummary = "commits: 0" });

    /// <summary>devcontext #9: the board sat entirely TODO through a 56-minute delivering session, and the
    /// owner's first question on opening the Face was why nothing was in progress.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MarkingInProgressComesBeforeTheFirstEdit(bool fixSession)
    {
        var p = fixSession ? Fix() : Deliver();

        Assert.Contains("conductor task --in-progress <id>", p, StringComparison.Ordinal);

        // Not merely present — present as an instruction that precedes editing.
        var marker = p.IndexOf("--in-progress", StringComparison.Ordinal);
        var beforeEdit = p.IndexOf("BEFORE your first edit", StringComparison.Ordinal);
        Assert.True(beforeEdit >= 0, "no template says when to mark in progress");
        Assert.True(Math.Abs(beforeEdit - marker) < 400, "the 'before your first edit' rule is not attached to the in-progress verb");
    }

    /// <summary>Session 36, measured in the engine's own output rather than reasoned about: a fix session
    /// repairs a checkpoint an earlier session already claimed, and the board REFUSES `--in-progress` on a
    /// DONE card — "will not reopen a claimed one; use `conductor task --todo` if you really mean to". So
    /// step 1 of the fix template asked for a move that always fails there, and the only escape it left
    /// unnamed, `--todo`, downgrades a real delivery to TODO if the repair dies before re-claiming.</summary>
    [Fact]
    public void TheFixTemplateSaysWhatToDoWhenTheBoardRefusesToReopenAClaimedCheckpoint()
    {
        var p = Fix();

        Assert.Contains("--in-progress <id>", p, StringComparison.Ordinal);
        Assert.Contains("already DONE", p, StringComparison.Ordinal);
        Assert.Contains("re-claim with fresh evidence", p, StringComparison.Ordinal);

        // …and a delivering session, whose checkpoint is not claimed yet, does not pay bytes for it.
        Assert.DoesNotContain("already DONE", Deliver(), StringComparison.Ordinal);
    }

    /// <summary>devcontext #8: a session wrote "CLAIMED" into the tracker at 02:13 and did not call the
    /// claim verb until 02:21. For eight minutes the run looked finished and the board was right to say TODO.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClaimingComesBeforeTheHandoffIsWritten(bool fixSession)
    {
        var p = fixSession ? Fix() : Deliver();

        Assert.Contains("conductor task --done <id> --evidence <path>", p, StringComparison.Ordinal);
        Assert.Contains("BEFORE you write the handoff", p, StringComparison.Ordinal);

        // The ordering has to survive in the step list too: claim, then hand off.
        var claim = p.IndexOf("--done <id> --evidence <path>", StringComparison.Ordinal);
        var handoff = p.IndexOf("handoff block", claim, StringComparison.Ordinal);
        Assert.True(handoff > claim, "the template tells the agent to write the handoff before claiming");
    }

    /// <summary>devcontext #8, second half: the MCP tools arrive deferred in the Claude Code harness, so the
    /// one mandatory channel gained a loading step. The fix asked for the CLI fallback on the SAME line.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeferredToolsNoteCarriesTheCliFallbackOnTheSameLine(bool fixSession)
    {
        var p = fixSession ? Fix() : Deliver();

        var line = p.Split('\n').FirstOrDefault(l => l.Contains("DEFERRED", StringComparison.Ordinal));
        Assert.NotNull(line);
        Assert.Contains("ToolSearch", line, StringComparison.Ordinal);
        Assert.Contains("CLI", line, StringComparison.Ordinal);
    }

    /// <summary>devcontext #5: a session blocked the foreground for 15 minutes and was correctly killed as
    /// stalled. It had the tools block; the rule was not attached to the step that runs the long thing.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheStepThatRunsTestsItselfNamesConductorBg(bool fixSession)
    {
        // Since the harness audit (2026-12-06) no step re-runs the whole battery - Conductor runs it
        // after the session exits - so the step that runs the session's OWN tests carries the rule.
        var p = fixSession ? Fix() : Deliver();

        // Everything above the tools block is the template's own step list.
        var steps = p[..p.IndexOf("## Conductor tools", StringComparison.Ordinal)];
        var runStep = steps.Split('\n').FirstOrDefault(l => l.Contains("narrowest", StringComparison.Ordinal) && l.Contains("conductor bg", StringComparison.Ordinal));
        Assert.True(runStep is not null, "the step that runs the session's own tests does not mention conductor bg");
        Assert.Contains("stall", runStep!, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Harness audit 2026-12-06 (F2): the battery runs after every session regardless, so a
    /// template that also orders the agent to re-run it, or to QA the previous session, pays for the
    /// same check twice.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NoStepOrdersTheWholeBatteryRerunOrAQaOfThePreviousSession(bool fixSession)
    {
        var p = fixSession ? Fix() : Deliver();
        var steps = p[..p.IndexOf("## Conductor tools", StringComparison.Ordinal)];
        Assert.DoesNotContain("Re-run the full gate battery", steps, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("QA THE PREVIOUS SESSION", steps, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Run the gate battery", steps, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>SC3.3's landmine, restated where sessions write prose: a literal brace in a handoff comes
    /// back through prompt composition as an unresolved placeholder and parks the run.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BraceDisciplineIsStatedWhereTheAgentWritesProse(bool fixSession)
    {
        var p = fixSession ? Fix() : Deliver();
        var line = p.Split('\n').FirstOrDefault(l => l.Contains("curly braces", StringComparison.Ordinal));
        Assert.NotNull(line);
        Assert.Contains("handoff", line, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>sk-platform note 3: two NoProgress verdicts and $3.82 of fix session for a stage whose whole
    /// output was a sibling-repo PR. SC4.3 made declared satellites count; the anchor commit is what carries
    /// the handoff and evidence, which still do not travel.</summary>
    [Fact]
    public void MultiRepoPlansGetTheAnchorCommitRuleWithTheirSatellitesNamed()
    {
        var plan = Plan();
        plan.SatelliteRepos = ["../sk-studio", "../elfine-site"];

        var p = Deliver(plan);

        Assert.Contains("land at least one commit HERE every session", p, StringComparison.Ordinal);
        Assert.Contains("sk-studio", p, StringComparison.Ordinal);
        Assert.Contains("elfine-site", p, StringComparison.Ordinal);
        Assert.Contains("land at least one commit HERE", Fix(plan), StringComparison.Ordinal);
    }

    /// <summary>The other half of the same rule: a single-repo plan must not pay prompt bytes for it.</summary>
    [Fact]
    public void SingleRepoPlansDoNotCarryTheAnchorCommitRule()
    {
        var p = Deliver();
        Assert.DoesNotContain("land at least one commit HERE", p, StringComparison.Ordinal);
        Assert.DoesNotContain("satellite", p, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Bug #15 is still open: a composed prompt past ~8191 chars is handed to a cmd.exe agent as a
    /// command-line ARGUMENT, the agent silently never runs, and the run still reports success. Lessons are
    /// prose and prose costs bytes, so the budget is pinned here — including the multi-repo case, which the
    /// existing 6000-char guard never renders. Pay for new prose by cutting old prose, never by raising this.</summary>
    /// <remarks>
    /// The budget is 7,900 rather than the ~8,191 the cliff actually sits at, and the difference is not
    /// decoration. One term of the composed prompt — <c>Environment.ProcessId</c> in the tools block — is a
    /// different width on every run, so a guard set flush against the measured size passes on a four-digit
    /// pid and fails on a six-digit one. It did: the SF6 battery came back red at exactly 8,000 chars on a
    /// prompt no commit had touched since this guard was written. The margin is what stops a budget test
    /// from being decided by the process table, and it also leaves room for a queued injection, which
    /// SC4.4 renders ABOVE everything else in the prompt.
    /// </remarks>
    [Fact]
    public void TheLessonsFitTheCommandLineBudgetEvenOnAMultiRepoPlan()
    {
        const int budget = 7_900;
        var plan = Plan();
        plan.SatelliteRepos = ["../sk-studio", "../elfine-site"];

        var tools = ToolContract.Render(plan);
        Assert.True(tools.Length < 6_000, $"tool contract with satellites is {tools.Length} chars — see bug #15 before growing it");

        // Both prompts are measured before either is asserted, so a fix session reading the battery output
        // learns every number in one run instead of one number per rebuild.
        var sizes = new[] { ("deliver", Deliver(plan).Length), ("fix", Fix(plan).Length) };
        var measured = string.Join(", ", sizes.Select(s => $"{s.Item1}={s.Item2}"));
        foreach (var (what, length) in sizes)
            Assert.True(length < budget, $"built-in {what} prompt is {length} chars, over the {budget} budget (cliff ~8191, bug #15). Measured this run: {measured}. Pay for new prose by cutting old prose.");
    }

    /// <summary>The lessons are prose, and prose is where braces get in. A rendered prompt with a stray
    /// brace is the exact failure SC3.3 parks on, so the templates themselves must stay clean.</summary>
    [Fact]
    public void TheRenderedPromptsCarryNoLiteralBraces()
    {
        var plan = Plan();
        plan.SatelliteRepos = ["../sk-studio"];

        Assert.DoesNotContain('{', Deliver(plan));
        Assert.DoesNotContain('{', Fix(plan));
    }
}
