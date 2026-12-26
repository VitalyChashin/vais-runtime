// Copyright (c) 2026 VAIS contributors.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root for license information.

namespace Vais.Agents.Hosting.Orleans;

[GenerateSerializer]
internal struct AgentInvocationSurrogate
{
    [Id(0)] public string Text;
    [Id(1)] public string? SessionId;
    [Id(2)] public Dictionary<string, string>? Metadata;
    [Id(3)] public (string Role, string Content)[]? History;
}

[RegisterConverter]
internal sealed class AgentInvocationConverter : IConverter<AgentInvocationRequest, AgentInvocationSurrogate>
{
    public AgentInvocationRequest ConvertFromSurrogate(in AgentInvocationSurrogate surrogate)
        => new(surrogate.Text, surrogate.SessionId, surrogate.Metadata, surrogate.History);

    public AgentInvocationSurrogate ConvertToSurrogate(in AgentInvocationRequest value) => new()
    {
        Text = value.Text,
        SessionId = value.SessionId,
        Metadata = value.Metadata?.ToDictionary(),
        History = value.InitialHistory?.ToArray(),
    };
}
