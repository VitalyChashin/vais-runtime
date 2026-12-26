// Copyright (c) 2026 VAIS contributors.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root for license information.

using System.Runtime.CompilerServices;

namespace Vais.Agents.Hosting.Orleans;

/// <summary>
/// Client-side <see cref="IAiAgent"/> adapter over an <see cref="IAiAgentGrain"/>.
/// Translates between the synchronous property surface of <see cref="IAiAgent"/> and the
/// async, grain-local authoritative state on the silo side.
/// </summary>
/// <remarks>
/// <para>
/// <b>Caching.</b> <see cref="History"/> and <see cref="SystemPrompt"/> are cached on the
/// client; the cache is refreshed after every <see cref="AskAsync"/>. Between turns the
/// properties return the last observed snapshot — stale if another client mutates the
/// grain concurrently. Call <see cref="AskAsync"/> or recreate the proxy via
/// <see cref="IAgentRuntime.GetOrCreate"/> if fresh state is required.
/// </para>
/// <para>
/// <b>Threading.</b> The proxy is designed for use from non-grain contexts (host services,
/// controllers, background workers). The <see cref="SystemPrompt"/> setter and
/// <see cref="Reset"/> block synchronously on the grain call; invoking them from inside
/// another grain's turn would deadlock the single-threaded grain scheduler. In those
/// contexts use the underlying <see cref="IAiAgentGrain"/> methods directly.
/// </para>
/// </remarks>
internal sealed class OrleansAiAgentProxy : IAiAgent, IStreamingAiAgent
{
    private readonly IAiAgentGrain _grain;
    private readonly string _agentId;
    private readonly GrainBackedAgentSession _session;
    private IReadOnlyList<ChatTurn> _historyCache = Array.Empty<ChatTurn>();
    private string? _systemPromptCache;
    private bool _cacheInitialised;

    public OrleansAiAgentProxy(IAiAgentGrain grain, string agentId)
    {
        ArgumentNullException.ThrowIfNull(grain);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        _grain = grain;
        _agentId = agentId;
        _session = new GrainBackedAgentSession(this);
    }

    public string? SystemPrompt
    {
        get
        {
            EnsureCache();
            return _systemPromptCache;
        }
        set
        {
            _grain.SetSystemPromptAsync(value).ConfigureAwait(false).GetAwaiter().GetResult();
            _systemPromptCache = value;
            _cacheInitialised = true;
        }
    }

    public IAgentSession Session => _session;

    public IReadOnlyList<ChatTurn> History
    {
        get
        {
            EnsureCache();
            return _historyCache;
        }
    }

    public Task<string> AskAsync(string userMessage, CancellationToken cancellationToken = default)
        => InvokeAsync(new AgentInvocationRequest(userMessage), cancellationToken);

    public async Task<string> InvokeAsync(AgentInvocationRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var reply = await _grain.InvokeAsync(request, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        _historyCache = await _grain.GetHistoryAsync().ConfigureAwait(false);
        _systemPromptCache = await _grain.GetSystemPromptAsync().ConfigureAwait(false);
        _cacheInitialised = true;
        return reply;
    }

    public IAsyncEnumerable<AgentEvent> StreamAsync(string userMessage, AgentContext context, CancellationToken cancellationToken)
        => StreamInvocationAsync(new AgentInvocationRequest(userMessage), context, cancellationToken);

    public async IAsyncEnumerable<AgentEvent> StreamInvocationAsync(
        AgentInvocationRequest request,
        AgentContext context,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var evt in _grain.StreamInvocationAsync(request, context, cancellationToken))
                yield return evt;
        }
        finally
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                _historyCache = await _grain.GetHistoryAsync().ConfigureAwait(false);
                _systemPromptCache = await _grain.GetSystemPromptAsync().ConfigureAwait(false);
                _cacheInitialised = true;
            }
            catch
            {
                // Cache refresh failed; leave existing cache (stale but not incorrect).
            }
        }
    }

    public void Reset()
    {
        _grain.ResetAsync().ConfigureAwait(false).GetAwaiter().GetResult();
        _historyCache = Array.Empty<ChatTurn>();
    }

    private void EnsureCache()
    {
        if (_cacheInitialised)
        {
            return;
        }

        _historyCache = _grain.GetHistoryAsync().ConfigureAwait(false).GetAwaiter().GetResult();
        _systemPromptCache = _grain.GetSystemPromptAsync().ConfigureAwait(false).GetAwaiter().GetResult();
        _cacheInitialised = true;
    }

    /// <summary>
    /// <see cref="IAgentSession"/> view over the grain's authoritative state. PR 1 scope:
    /// <see cref="History"/> is a live view onto the proxy's cache, <see cref="ResetAsync"/>
    /// forwards to the grain, and <see cref="AppendAsync"/> throws — history is authored
    /// by the grain via <see cref="IAiAgentGrain.AskAsync"/>, not by external writers.
    /// Direct-append use cases are served by the dedicated per-session grain in PR 3.
    /// </summary>
    private sealed class GrainBackedAgentSession : IAgentSession
    {
        private readonly OrleansAiAgentProxy _owner;

        public GrainBackedAgentSession(OrleansAiAgentProxy owner)
        {
            _owner = owner;
        }

        public string SessionId => _owner._agentId;

        public string AgentId => _owner._agentId;

        public IReadOnlyList<ChatTurn> History => _owner.History;

        public ValueTask AppendAsync(ChatTurn turn, CancellationToken cancellationToken = default)
            => throw new NotSupportedException(
                "OrleansAiAgentProxy.Session does not support direct appends in v0.4. " +
                "History is authored by IAiAgentGrain.AskAsync on the silo. Use the " +
                "per-session grain APIs (IAgentSessionGrain) when they ship in PR 3.");

        public async ValueTask ResetAsync(CancellationToken cancellationToken = default)
        {
            await _owner._grain.ResetAsync().ConfigureAwait(false);
            _owner._historyCache = Array.Empty<ChatTurn>();
        }
    }
}
