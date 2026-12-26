// Copyright (c) 2026 VAIS contributors.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root for license information.

using System.Text.Json;

namespace Vais.Agents.Hosting.Orleans;

/// <summary>
/// Default <see cref="IGraphCheckpointGrain"/> implementation. Persists one graph-run's
/// checkpoint JSON under the same storage name as <see cref="AiAgentGrain"/>
/// (<see cref="AiAgentGrain.StorageName"/>) so hosts only have to register one grain
/// storage for the whole stack.
/// </summary>
public sealed class GraphCheckpointGrain : Grain, IGraphCheckpointGrain
{
    private readonly IPersistentState<GraphCheckpointGrainState> _state;

    /// <summary>Grain constructor. Dependencies resolved from silo DI.</summary>
    public GraphCheckpointGrain(
        [PersistentState("graph-checkpoint", AiAgentGrain.StorageName)] IPersistentState<GraphCheckpointGrainState> state)
    {
        ArgumentNullException.ThrowIfNull(state);
        _state = state;
    }

    /// <inheritdoc />
    public Task<GraphCheckpointSurrogate?> GetAsync()
    {
        if (_state.State.HasCheckpoint)
        {
            return Task.FromResult<GraphCheckpointSurrogate?>(_state.State.Checkpoint);
        }
        return Task.FromResult<GraphCheckpointSurrogate?>(null);
    }

    /// <inheritdoc />
    public async Task SaveAsync(GraphCheckpointSurrogate checkpoint)
    {
        var incoming = OrleansCheckpointer.Deserialize(checkpoint);
        var owner = _state.State.HasCheckpoint
            ? OrleansCheckpointer.Deserialize(_state.State.Checkpoint).ResumeAttemptId : null;
        if (owner != incoming.ResumeAttemptId)
            throw new InvalidOperationException("Stale checkpoint writer.");
        if (owner is not null)
            checkpoint.CheckpointJson = JsonSerializer.Serialize(incoming.ForStorage());
        await CommitAsync(checkpoint);
    }

    /// <inheritdoc />
    public async Task<bool> TryClaimResumeAsync(string expectedJson, string attemptId)
    {
        ArgumentException.ThrowIfNullOrEmpty(attemptId);
        if (!_state.State.HasCheckpoint) return false;
        var checkpoint = _state.State.Checkpoint;
        var current = OrleansCheckpointer.Deserialize(checkpoint);
        if (!current.CanResumeFrom(JsonSerializer.Deserialize<GraphCheckpoint>(expectedJson)!)) return false;
        checkpoint.CheckpointJson = JsonSerializer.Serialize(current with
        {
            PendingInterruptId = null,
            ResumeAttemptId = attemptId,
        });
        checkpoint.SavedAt = DateTimeOffset.UtcNow;
        await CommitAsync(checkpoint);
        return true;
    }

    private async Task CommitAsync(GraphCheckpointSurrogate checkpoint)
    {
        _state.State.HasCheckpoint = true;
        _state.State.Checkpoint = checkpoint;
        try { await _state.WriteStateAsync(); }
        catch
        {
            // Reload from storage on the next call after an ambiguous write.
            DeactivateOnIdle();
            throw;
        }
    }

    /// <inheritdoc />
    public async Task ClearAsync()
    {
        await _state.ClearStateAsync();
        _state.State.HasCheckpoint = false;
        _state.State.Checkpoint = default;
        DeactivateOnIdle();
    }
}
