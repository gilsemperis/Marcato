using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Marcato.WorkflowNet;
using Marcato.WorkflowNet.PowerShell;

namespace Marcato.WorkflowNet.PowerShell.Tests;

/// <summary>
/// Substrate tests for the PowerShell-hosting layer: a script step runs and merges its output,
/// a fork runs branches on distinct runspaces concurrently, and a guard evaluates a PS condition.
/// These spin a real in-process runspace pool.
/// </summary>
public class ScriptBlockActivityTests : IDisposable
{
    private readonly ScriptRunspacePool _pool = new(maxConcurrency: 4);

    public void Dispose() => _pool.Dispose();

    private static async Task<IReadOnlyList<WorkflowEvent>> RunAsync(WorkflowNet net, string id)
    {
        var log = new InMemoryWorkflowEventLog();
        var engine = new WorkflowEngine(eventLog: log);
        var instance = engine.CreateInstance(net, id);
        await engine.ExecuteToCompletion(instance);
        instance.Status.Should().Be(WorkflowInstanceStatus.Completed);
        return await log.ReadInstanceAsync(id);
    }

    private static IReadOnlyDictionary<string, object> FinalToken(IReadOnlyList<WorkflowEvent> events) =>
        events.OfType<TransitionCompletedEvent>().Last().OutputData;

    [Fact]
    public async Task ScriptStep_MergesEmittedHashtableOntoToken()
    {
        var net = new ActivityWorkflowBuilder("one-step")
            .Activity(new ScriptBlockActivity("emit", "@{ greeting = 'hello'; n = 1 + 2 }", _pool))
            .Build();

        var final = FinalToken(await RunAsync(net, "t1"));

        final["greeting"].Should().Be("hello");
        Convert.ToInt32(final["n"]).Should().Be(3);
    }

    [Fact]
    public async Task Fork_RunsBranchesConcurrently_OnDistinctRunspaces()
    {
        // Each branch sleeps, then records the runspace thread under its own (disjoint) key.
        static string Branch(string key) =>
            $"Start-Sleep -Milliseconds 400; @{{ {key} = [System.Threading.Thread]::CurrentThread.ManagedThreadId }}";

        var net = new ActivityWorkflowBuilder("fork")
            .Fork(f => f
                .Branch(b => b.Activity(new ScriptBlockActivity("a", Branch("a"), _pool)))
                .Branch(b => b.Activity(new ScriptBlockActivity("b", Branch("b"), _pool)))
                .Branch(b => b.Activity(new ScriptBlockActivity("c", Branch("c"), _pool))))
            .Build();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var final = FinalToken(await RunAsync(net, "t2"));
        sw.Stop();

        // All three branch outputs merged.
        var threads = new[] { "a", "b", "c" }.Select(k => Convert.ToInt32(final[k])).ToList();
        threads.Should().HaveCount(3);
        // Concurrency proof: ran on more than one runspace thread, and faster than 3x400ms serial.
        threads.Distinct().Count().Should().BeGreaterThan(1);
        sw.ElapsedMilliseconds.Should().BeLessThan(1000);
    }

    [Fact]
    public async Task Script_SeesCuratedContext_InstanceId_Config_Variables()
    {
        var net = new ActivityWorkflowBuilder("ctx")
            .Activity(new ScriptBlockActivity(
                "emit",
                "@{ id = $instanceId; wf = $workflowName; t = $config['threshold']; dc = $workflowVariables['datacenter'] }",
                _pool,
                new Dictionary<string, object> { ["threshold"] = 80 }))
            .Build();

        var log = new InMemoryWorkflowEventLog();
        var engine = new WorkflowEngine(eventLog: log);
        var instance = engine.CreateInstance(net, "ctx-1",
            new Dictionary<string, object> { ["datacenter"] = "dc-east-1" });
        await engine.ExecuteToCompletion(instance);

        var final = FinalToken(await log.ReadInstanceAsync("ctx-1"));
        final["id"].Should().Be("ctx-1");
        final["wf"].Should().Be("ctx");
        Convert.ToInt32(final["t"]).Should().Be(80);
        final["dc"].Should().Be("dc-east-1");
    }

    [Fact]
    public void Guard_EvaluatesPowerShellCondition()
    {
        var guard = PowerShellGuard.Compile("$data['status'] -eq 'alert'", _pool);

        guard(new Dictionary<string, object> { ["status"] = "alert" }).Should().BeTrue();
        guard(new Dictionary<string, object> { ["status"] = "ok" }).Should().BeFalse();
    }

    [Fact]
    public async Task ScriptStep_RespectsTimeout_AndStopsPromptly()
    {
        var net = new ActivityWorkflowBuilder("ps-timeout")
            .Activity(new ScriptBlockActivity("slow", "Start-Sleep -Seconds 30; @{ done = $true }", _pool),
                      TimeSpan.FromMilliseconds(400))
            .Build();
        var log = new InMemoryWorkflowEventLog();
        var engine = new WorkflowEngine(eventLog: log);
        var instance = engine.CreateInstance(net, "pst-1");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await engine.ExecuteToCompletion(instance);
        sw.Stop();

        // PowerShell.Stop() interrupted Start-Sleep, so we return far sooner than 30s.
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
        instance.Status.Should().NotBe(WorkflowInstanceStatus.Completed);
        (await log.ReadInstanceAsync("pst-1")).OfType<TransitionFailedEvent>()
            .Should().Contain(e => e.ErrorType == nameof(TimeoutException));
    }
}
