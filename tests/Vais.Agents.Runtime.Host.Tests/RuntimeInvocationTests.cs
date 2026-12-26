// Copyright (c) 2026 VAIS contributors.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root for license information.

using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Orleans.TestingHost;
using Vais.Agents.Control;
using Vais.Agents.Control.Http;
using Vais.Agents.Control.InProcess;
using Vais.Agents.Core;
using Vais.Agents.Eval;
using Vais.Agents.Gateways.OpenAiCompat;
using Vais.Agents.Hosting.Orleans;
using Vais.Agents.Orchestration.Graph.MicrosoftAgentFramework;
using Xunit;

namespace Vais.Agents.Runtime.Host.Tests;

public sealed class RuntimeInvocationTests : IClassFixture<RuntimeInvocationTests.Silos>
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private readonly TestCluster cluster;
    private readonly InMemoryAgentRegistry registry = new();
    private readonly OrleansAgentRuntime runtime;
    private readonly AgentLifecycleManager agents;

    public RuntimeInvocationTests(Silos silos)
    {
        cluster = silos.Cluster;
        runtime = new OrleansAgentRuntime(cluster.GrainFactory);
        agents = new AgentLifecycleManager(registry, runtime);
    }

    public sealed class Silos : IAsyncLifetime
    {
        public TestCluster Cluster { get; } = new TestClusterBuilder(2)
            .AddSiloBuilderConfigurator<SiloSetup>().Build();

        public Task InitializeAsync() => Cluster.DeployAsync();
        public async Task DisposeAsync()
        {
            await Cluster.StopAllSilosAsync();
            await Cluster.DisposeAsync();
        }
    }

    public sealed class SiloSetup : ISiloConfigurator
    {
        public void Configure(ISiloBuilder silo)
        {
            silo.AddMemoryGrainStorage(AiAgentGrain.StorageName);
            silo.ConfigureServices(services =>
            {
                services.AddSingleton<ICompletionProvider, Probe>();
                services.ConfigureAgentGrains();
                services.AddSingleton<IEvalResultStore, LoggingEvalResultStore>();
                services.AddSingleton<IAgentLifecycleManager>(sp =>
                {
                    var registry = new InMemoryAgentRegistry();
                    registry.Register(new AgentManifest("eval-agent", "1.0", Handler: new AgentHandlerRef("declarative"),
                        Protocols: [new ProtocolBinding("Http")], Tools: []));
                    return new AgentLifecycleManager(registry, new OrleansAgentRuntime(sp.GetRequiredService<Orleans.IGrainFactory>()));
                });
            });
        }
    }

    [Fact]
    public async Task Eval_cases_seed_their_own_conversation()
    {
        var suite = new EvalSuiteManifest("dialog", "1")
        {
            Spec = new EvalSuiteSpec
            {
                AgentId = "eval-agent",
                Cases =
                [
                    new EvalCase { Id = "a", Input = "eval-first",
                        InitialHistory = [new("user", "A"), new("assistant", "B")] },
                    new EvalCase { Id = "b", Input = "eval-second" },
                ],
            },
        };
        var grain = cluster.GrainFactory.GetGrain<IEvalRunGrain>(Guid.NewGuid().ToString("N"));
        await grain.StartAsync(JsonSerializer.Serialize(suite, JsonSerializerOptions.Web), "test");
        Assert.Equal("User:A|Assistant:B|User:eval-first", await Probe.FirstCase.Task.WaitAsync(Timeout));
        Assert.Equal("User:eval-second", await Probe.SecondCase.Task.WaitAsync(Timeout));
    }

    private ValueTask<AgentHandle> CreateAgentAsync() =>
        agents.CreateAsync(new AgentManifest("test-agent", "1.0",
            Handler: new AgentHandlerRef("declarative"), Protocols: [new ProtocolBinding("Http")], Tools: []));

    [Fact]
    public async Task Cancel_reaches_provider_inside_grain()
    {
        var agent = await CreateAgentAsync();
        var call = agents.InvokeAsync(agent, new AgentInvocationRequest("block", "cancel")).AsTask();
        await Probe.Entered.Task.WaitAsync(Timeout);
        try
        {
            await agents.CancelAsync(agent with { Version = "latest" });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(Timeout));
            await Probe.Cancelled.Task.WaitAsync(Timeout);
        }
        finally { Probe.Release.TrySetResult(); }
    }

    [Fact]
    public async Task Invoke_replaces_history_before_the_current_question()
    {
        var agent = await CreateAgentAsync();
        var request = new AgentInvocationRequest("C", "seed", InitialHistory: [("user", "A"), ("assistant", "B")]);
        for (int i = 0; i < 2; i++)
        {
            await agents.InvokeAsync(agent, request);
            Assert.Equal("User:A|Assistant:B|User:C", Probe.Last);
        }
    }

    [Fact]
    public async Task Json_and_stream_use_the_same_conversation()
    {
        await CreateAgentAsync();
        using var host = await StartHostAsync();
        using var http = host.GetTestClient();
        await Turn("invoke", "one", "mixed", "User:one");
        await Turn("invoke/stream", "two", "mixed", "User:one|Assistant:ok|User:two");
        await Turn("invoke/stream", "other", "separate", "User:other");
        await Turn("invoke", "three", "mixed", "User:one|Assistant:ok|User:two|Assistant:ok|User:three");

        async Task Turn(string route, string text, string session, string expected)
        {
            using var reply = await http.PostAsJsonAsync("/v1/agents/test-agent/" + route,
                new AgentInvocationRequest(text, session));
            reply.EnsureSuccessStatusCode();
            if (route.EndsWith("/stream", StringComparison.Ordinal))
                Assert.Contains("event: turn.completed", await reply.Content.ReadAsStringAsync());
            Assert.Equal(expected, Probe.Last);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Gateway_and_HTTP_preserve_replacement_history(bool stream)
    {
        await CreateAgentAsync();
        using var host = await StartHostAsync();
        using var client = host.GetTestClient();
        var path = stream ? "/v1/agents/test-agent/invoke/stream" : "/v1/agents/test-agent/invoke";
        var request = new AgentInvocationRequest("C", "wire", InitialHistory: [("user", "A"), ("assistant", "B")]);
        using var reply = await client.PostAsJsonAsync(path, request);
        reply.EnsureSuccessStatusCode();
        Assert.Equal("User:A|Assistant:B|User:C", Probe.Last);

        using var compat = await client.PostAsJsonAsync("/v1/chat/completions", new
        {
            model = "agent:test-agent", stream,
            messages = new[]
            {
                new { role = "user", content = "first" },
                new { role = "assistant", content = "second" },
                new { role = "user", content = "third" },
            },
        });
        compat.EnsureSuccessStatusCode();
        if (stream) Assert.Contains("[DONE]", await compat.Content.ReadAsStringAsync());
        Assert.Equal("User:first|Assistant:second|User:third", Probe.Last);
    }

    [Fact]
    public async Task Empty_history_clears_and_invalid_history_leaves_the_conversation_intact()
    {
        var agent = await CreateAgentAsync();
        await agents.InvokeAsync(agent, new AgentInvocationRequest("old", "reset"));
        var invalid = new AgentInvocationRequest("bad", "reset", InitialHistory: [("user", "one"), ("invalid", "two")]);
        await Assert.ThrowsAsync<ArgumentException>(() => agents.InvokeAsync(agent, invalid).AsTask());
        await agents.InvokeAsync(agent, new AgentInvocationRequest("next", "reset"));
        Assert.Equal("User:old|Assistant:ok|User:next", Probe.Last);
        await agents.InvokeAsync(agent, new AgentInvocationRequest("new", "reset", InitialHistory: []));
        Assert.Equal("User:new", Probe.Last);
    }

    [Fact]
    public async Task Same_public_session_id_is_isolated_by_tenant_and_caller()
    {
        var accessor = new AsyncLocalAgentContextAccessor();
        var manager = new AgentLifecycleManager(registry, runtime, contextAccessor: accessor);
        var agent = await CreateAgentAsync();
        await Turn("north", "alice", "A", "User:A");
        await Turn("south", "alice", "B", "User:B");
        await Turn("north", "bob", "C", "User:C");
        await Turn("north", "alice", "D", "User:A|Assistant:ok|User:D");

        async Task Turn(string tenant, string user, string text, string expected)
        {
            using var scope = accessor.Push(new AgentContext(TenantId: tenant, UserId: user));
            var result = await manager.InvokeAsync(agent, new AgentInvocationRequest(text, "shared"));
            Assert.Equal("shared", result.SessionId);
            Assert.Equal(expected, Probe.Last);
        }
    }

    [Fact]
    public async Task Denied_stream_is_audited_once_before_any_provider_call()
    {
        await CreateAgentAsync();
        var policy = new DenyInvoke();
        using var host = await StartHostAsync(services =>
            services.AddSingleton<IAgentLifecycleManager>(new AgentLifecycleManager(registry, runtime, policy, policy)));
        using var client = host.GetTestClient();
        Probe.Last = null;
        using var reply = await client.PostAsJsonAsync("/v1/agents/test-agent/invoke/stream",
            new AgentInvocationRequest("denied", "blocked"));
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, reply.StatusCode);
        Assert.Null(Probe.Last);
        var entry = Assert.Single(policy.Entries);
        Assert.False(entry.Allowed);
        Assert.Equal(PolicyOperation.Invoke, entry.Operation);
    }

    private sealed class DenyInvoke : IAgentPolicyEngine, IAuditLog
    {
        public List<AuditLogEntry> Entries { get; } = [];
        public ValueTask<PolicyDecision> EvaluateAsync(PolicyOperation operation, AgentManifest? manifest,
            AgentPrincipal? principal, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(PolicyDecision.Deny("blocked"));
        public ValueTask AppendAsync(AuditLogEntry entry, CancellationToken cancellationToken = default)
        {
            Entries.Add(entry);
            return ValueTask.CompletedTask;
        }
    }

    private async Task<IHost> StartHostAsync(Action<IServiceCollection>? configure = null)
    {
        return await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddSingleton<IAgentRegistry>(registry);
                services.AddSingleton<IAgentRuntime>(runtime);
                services.AddSingleton<IAgentLifecycleManager>(agents);
                configure?.Invoke(services);
                services.AddAgentControlPlane();
                services.AddOpenAiCompatGateway();
                services.AddPassThroughIdentityResolver();
                services.AddInMemoryModelRouter(_ => { });
                services.AddRouting();
            });
            web.Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapAgentControlPlane();
                    endpoints.MapOpenAiCompat();
                });
            });
        }).StartAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_consumed_pause_stays_consumed_until_the_owner_commits_a_new_one(bool useOrleans)
    {
        IGraphCheckpointer store = useOrleans ? new OrleansCheckpointer(cluster.GrainFactory) : new InMemoryCheckpointer();
        var pause = new GraphCheckpoint(Guid.NewGuid().ToString("N"), "graph", "1",
            new Dictionary<string, JsonElement>(), "wait", 1, "pause", false, DateTimeOffset.UtcNow);
        await store.SaveAsync(pause);
        Assert.False(await store.TryClaimResumeAsync(pause with { GraphVersion = "2" }, "wrong"));
        Assert.True(await store.TryClaimResumeAsync(pause, "first"));
        Assert.False(await store.TryClaimResumeAsync(pause, "duplicate"));
        var claimed = (await store.LoadAsync(pause.RunId))!;
        Assert.Null(claimed.PendingInterruptId);
        Assert.Equal("first", claimed.ResumeAttemptId);
        var next = pause with { PendingInterruptId = "next", SuperStepIndex = 5 };
        await claimed.BindWriter(store).SaveAsync(next);
        Assert.False(await store.TryClaimResumeAsync(pause, "stale"));
        Assert.True(await store.TryClaimResumeAsync(next, "second"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => claimed.BindWriter(store).SaveAsync(next).AsTask());
        Assert.Equal("second", (await store.LoadAsync(pause.RunId))!.ResumeAttemptId);
    }

    [Fact]
    public async Task Only_one_manager_can_resume_the_same_pause()
    {
        var node = new CountingNode();
        var checkpoints = new OrleansCheckpointer(cluster.GrainFactory);
        var coordinator = new OrleansGraphRunCoordinator(cluster.GrainFactory);
        var graphRegistry = new InMemoryAgentGraphRegistry();
        AgentGraphLifecycleManager Manager() => new(graphRegistry, registry, agents, checkpoints,
            orchestratorFactory: (m, id) => new MafGraphOrchestrator(m, registry, agents,
                codeNodeResolver: _ => node, runIdFactory: () => id, checkpointer: checkpoints),
            coordinator: coordinator);
        var graphs = Manager();
        var handle = await graphs.CreateAsync(new AgentGraphManifest("demo-graph", "1.0", Entry: "wait",
            Nodes: [new GraphNode("wait", "Interrupt", InterruptReason: "review"),
                new GraphNode("count", "Code", HandlerRef: new GraphHandlerRef("counter")), new GraphNode("end", "End")],
            Edges: [new GraphEdge("wait", "count"), new GraphEdge("count", "end")]));
        var paused = await graphs.InvokeAsync(handle, new GraphInvocationRequest(new Dictionary<string, JsonElement>()));
        var resume = new GraphResumeRequest(paused.RunId, paused.PendingInterruptId ?? throw new Exception("No interrupt"));
        using var host = await StartHostAsync(services =>
        {
            services.AddSingleton<IAgentGraphRegistry>(graphRegistry);
            services.AddSingleton<IAgentGraphLifecycleManager>(Manager());
        });
        using var http = host.GetTestClient();
        var path = $"/v1/graphs/demo-graph/runs/{paused.RunId}/resume";
        var first = graphs.ResumeAsync(handle, resume).AsTask();
        await node.First.Task.WaitAsync(Timeout);
        try
        {
            foreach (var suffix in new[] { "", "/stream" })
            {
                using var loser = await http.PostAsJsonAsync(path + suffix, resume);
                Assert.Equal(System.Net.HttpStatusCode.Conflict, loser.StatusCode);
                Assert.NotEqual("text/event-stream", loser.Content.Headers.ContentType?.MediaType);
                using var bad = await http.PostAsJsonAsync(path + suffix, resume with { RunId = "other" });
                Assert.Equal(System.Net.HttpStatusCode.BadRequest, bad.StatusCode);
            }
            var second = Manager().ResumeAsync(handle, resume).AsTask();
            await Assert.ThrowsAsync<GraphRunConflictException>(() => second.WaitAsync(Timeout));
        }
        finally { node.Release.TrySetResult(); }
        Assert.True((await first.WaitAsync(Timeout)).IsComplete);
        Assert.Equal(1, node.Calls);
        await Assert.ThrowsAsync<GraphAlreadyCompleteException>(() => graphs.ResumeAsync(handle, resume).AsTask());
    }

    private sealed class Probe : ICompletionProvider, IStreamingCompletionProvider
    {
        public string ProviderName => "probe";
        public static readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public static readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public static readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public static readonly TaskCompletionSource<string> FirstCase = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public static readonly TaskCompletionSource<string> SecondCase = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public static string? Last;

        private static void Capture(CompletionRequest request) =>
            Last = string.Join("|", request.History.Select(t => $"{t.Role}:{t.Text}"));

        public async IAsyncEnumerable<CompletionUpdate> StreamAsync(CompletionRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            Capture(request);
            yield return new CompletionUpdate(TextDelta: "ok");
        }

        public async Task<CompletionResponse> CompleteAsync(CompletionRequest request, CancellationToken cancellationToken = default)
        {
            Capture(request);
            if (request.History.Last().Text == "eval-first") FirstCase.TrySetResult(Last!);
            if (request.History.Last().Text == "eval-second") SecondCase.TrySetResult(Last!);
            if (request.History.Last().Text == "block")
            {
                Entered.TrySetResult();
                try { await Release.Task.WaitAsync(Timeout, cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    Cancelled.TrySetResult();
                    throw;
                }
            }
            return new CompletionResponse("ok");
        }
    }

    private sealed class CountingNode : IGraphCodeNode
    {
        public int Calls;
        public readonly TaskCompletionSource First = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<IReadOnlyDictionary<string, JsonElement>> ExecuteAsync(
            IReadOnlyDictionary<string, JsonElement> input, AgentContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            First.TrySetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            return new Dictionary<string, JsonElement>();
        }
    }
}
