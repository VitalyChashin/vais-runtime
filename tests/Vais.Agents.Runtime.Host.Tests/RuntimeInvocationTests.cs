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
            });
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
                services.AddRouting();
            });
            web.Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(endpoints => endpoints.MapAgentControlPlane());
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
            if (request.History.Last().Text == "block")
            {
                using var registration = cancellationToken.Register(() => Cancelled.TrySetResult());
                Entered.TrySetResult();
                await Release.Task.WaitAsync(Timeout, cancellationToken);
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
