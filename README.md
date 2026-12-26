# Vais Runtime

[![Build](https://github.com/VitalyChashin/vais-runtime/actions/workflows/ci.yml/badge.svg)](.github/workflows/ci.yml)
[![License: Apache 2.0](https://img.shields.io/badge/license-Apache_2.0-blue.svg)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4.svg)](global.json)

**A self-hosted runtime for AI agents and multi-agent graphs.** Deploy agents from YAML, control how they call models and tools, and test changes before rollout.

Platform teams operate one .NET service. Developers publish agents with `vais apply` without rebuilding the host. The **server-side agent harness** manages the model and tool loop, session history, and shared gateway rules. Start with a prompt and a model, then add custom logic in C#, Python, or a container.

[Try it without an API key](#try-the-agent-loop) · [Run the server](#run-the-server) · [Compare two runs](#compare-two-runs) · [Documentation](docs/index.md)

> **Pre-alpha.** Build the runtime and CLI from source. APIs can change. The default local server keeps state in memory.

## What happens when you change a prompt?

A support team wants shorter answers. Will the bot still help a customer who was charged twice? The [support bot manifest](samples/EvalContinuousMonitor/agent.yaml) starts with this prompt.

```yaml
systemPrompt:
  inline: |
    You are a helpful customer support assistant.
    Acknowledge the customer's issue, then propose a concrete next step.
    Keep replies under 80 words.
```

Run the same evaluation suite before and after changing the word limit. Use `vais eval diff` to see which cases regressed. The [evaluation guide](docs/agent-developer/evaluate-an-agent.md#step-6--baseline-and-diff) illustrates one possible outcome.

| Support request | Original prompt | Shorter prompt |
| --- | --- | --- |
| Request a refund | Pass | Pass |
| Report a duplicate charge | Pass | **Fail** — helpfulness fell below the 0.60 threshold |
| Recover account access | Pass | Pass |

The team can now review the billing response before shipping the shorter prompt. [Try this comparison](#compare-two-runs).

## Inside the harness

![An agent calls models and MCP tools through separate gateways. The host manages context, state, and telemetry.](docs/images/harness.png)

For a declarative agent, the harness assembles the prompt and history, calls the model, dispatches tool requests, and feeds results back to the model until it has an answer or reaches a configured limit.

- **Control model calls.** Share an [LLM gateway](docs/concepts/gateway-config-control-plane.md) across agents for logging, rate limits, and fallback.
- **Control tool calls.** Use the [MCP gateway](docs/guides/gate-tool-calls-with-the-tool-gateway.md) to validate arguments, restrict tools, and bound response size.
- **Bound each run.** Set [budgets](docs/reference/budget.md) for model turns, tool calls, tokens, and elapsed time. The loop checks elapsed time between turns.

## Try the agent loop

Use the [.NET 10 SDK](global.json) to run a scripted weather agent in memory. This example needs neither Docker nor an API key. It exercises the same agent loop that the host uses for declarative agents.

```bash
git clone https://github.com/VitalyChashin/vais-runtime.git
cd vais-runtime
```

Build the four local packages at the version pinned by [HelloStreamingTools](samples/HelloStreamingTools/HelloStreamingTools.csproj). The commands work in Bash and PowerShell.

```bash
dotnet pack src/Vais.Agents.Abstractions -c Release -o artifacts/packages -p:Version=0.15.0-preview
dotnet pack src/Vais.Agents.Control.Abstractions -c Release -o artifacts/packages -p:Version=0.15.0-preview
dotnet pack src/Vais.Agents.Core -c Release -o artifacts/packages -p:Version=0.15.0-preview
dotnet pack src/Vais.Agents.Hosting.InMemory -c Release -o artifacts/packages -p:Version=0.15.0-preview
dotnet run --project samples/HelloStreamingTools
```

Watch for `ToolCallStarted` and `ToolCallCompleted` between the two parts of the answer. The [sample](samples/HelloStreamingTools/Program.cs) ends with these counts.

```text
tool invocations: 1
session turns: 2 (user + final assistant)
```

## Run the server

For the support bot, use Docker, the [.NET 10 SDK](global.json), and an `OPENAI_API_KEY` set in your shell. Model calls use your OpenAI account. From the [repository root](#try-the-agent-loop), build the image and install the CLI. Skip the two CLI setup commands if you already have this version of `vais` on your path.

> **Build note.** NuGet audit can block the server and CLI builds with `NU1903` for dependencies pinned in [Directory.Packages.props](Directory.Packages.props). The [scripted demo](#try-the-agent-loop) uses a smaller set of packages and runs independently.

```bash
docker build -f src/Vais.Agents.Runtime.Host/Dockerfile -t vais-agents-runtime:local .
dotnet pack src/Vais.Agents.Cli -c Release -o artifacts/packages
dotnet tool install -g Vais.Agents.Cli --version 0.0.1-alpha --add-source ./artifacts/packages
docker run --rm -d --name vais -p 127.0.0.1:8080:8080 -e OPENAI_API_KEY vais-agents-runtime:local
```

Wait for `http://127.0.0.1:8080/readyz` to report `Healthy`. Use `docker logs vais` to inspect startup. Then connect the CLI, publish the support bot, and ask it about a duplicate charge.

```bash
vais config set-context local --server http://127.0.0.1:8080
vais config use-context local
vais apply -f samples/EvalContinuousMonitor/agent.yaml
vais invoke support-bot --session billing-demo --text "I was charged twice for plan Pro last Tuesday."
```

Look for an acknowledgment and a concrete next step. You can also connect [Vais Workbench](workbench/docs/quickstart.md) to `http://127.0.0.1:8080` to browse manifests, deploy changes, and test agents from a desktop app.

## Deploy a graph

On the same server, publish two agents and [a graph](samples/graph-yaml-authored/qa-pipeline.yaml) that classifies the question and generates a reply. Use Bash for the inline JSON below.

```bash
vais apply -f samples/graph-yaml-authored/classifier.yaml
vais apply -f samples/graph-yaml-authored/responder.yaml
vais apply -f samples/graph-yaml-authored/qa-pipeline.yaml
vais invoke-graph qa-pipeline --initial-state '{"input":"Why is the sky blue?"}' --stream
```

Watch the `classify` and `respond` nodes run in sequence. For a planner, researcher, and reporter with an MCP fetch tool and shared gateways, see the [multi-agent quickstart](QUICKSTART.md). It uses a separate Docker Compose stack on port 8080.

## Compare two runs

1. With the support bot deployed, [define and apply the three-case evaluation suite](docs/agent-developer/evaluate-an-agent.md#step-2--author-the-suite). It targets the same `support-bot` ID.
2. Run `vais eval run support-bot-regression --wait` and save the printed `evalRunId`.
3. Change the word limit in [the prompt](samples/EvalContinuousMonitor/agent.yaml). Reapply the agent with `vais apply -f samples/EvalContinuousMonitor/agent.yaml` and run the same suite again.
4. Compare the IDs with `vais eval diff <base-run-id> <candidate-run-id>`. Use `vais eval results <candidate-run-id> -o junit` to export a CI report.

For a suite that also checks whether the agent searched a knowledge base, see [EvalRegression](samples/EvalRegression/README.md). It needs an MCP server with a `search_kb` tool.

### Investigate a failure

With the [run health stores](docs/guides/diagnose-over-mcp.md) configured, inspect a graph run with `vais diagnose run <graph-id> <run-id>` or query `/design-mcp` from a coding assistant. The [failure taxonomy](docs/concepts/failure-taxonomy.md) helps distinguish a failed tool call from a poor answer.

Operators can [review proposed recipes](docs/guides/induce-and-approve-recipes.md) and [publish recurring failure patterns](docs/guides/failure-prior-induction.md) for future agent authors. These opt-in workflows require additional storage and configuration.

### Clean up

Run `docker stop vais` to remove the demo container and free port 8080. This discards its in-memory state.

## Deployment and persistence

![The CLI and Kubernetes operator publish manifests to an Orleans host that connects to model APIs, MCP servers, storage, and telemetry backends.](docs/images/deployment.png)

| Decision | Options |
| --- | --- |
| Where to run | [Docker and Compose](docs/devops/deploy-runtime-on-docker.md) or [Kubernetes](docs/devops/deploy-runtime-on-kubernetes.md) with an optional [operator](docs/concepts/kubernetes-operator.md) |
| What to persist | Local memory by default. Configure [PostgreSQL](docs/devops/add-postgres-persistence.md) or [Redis](docs/devops/add-redis-persistence.md) for persistent grain state. |
| Who can act | Configure [OIDC](docs/guides/configure-oidc-identity.md) and [OPA policies](docs/guides/gate-agents-with-opa.md) before sharing the service. Both are optional in the local setup. |
| What to observe | [OpenTelemetry and Langfuse](docs/devops/wire-langfuse.md) for traces and [Prometheus and Grafana](docs/devops/wire-prometheus-and-grafana.md) for metrics |

With persistent storage, the host can recover saved conversation history and [resume a graph from a checkpoint](docs/guides/run-resumable-graphs-on-orleans.md). Treat resumption as an explicit operation. Serialize resume requests for the same pause and make external writes idempotent. A checkpoint alone cannot guarantee that an interrupted tool call runs exactly once.

## Documentation

- **Build agents** with the [developer tutorials](docs/agent-developer/index.md), [samples](samples/README.md), and [manifest reference](docs/reference/manifest-schema.md).
- **Extend the harness** with [C#, Python, or container plugins](docs/deep-development/index.md) and [custom middleware](docs/extensions/index.md).
- **Connect applications** through the [OpenAI-compatible gateway](docs/guides/expose-openai-compatible-gateway.md), [MCP](docs/guides/host-agents-as-mcp-tools.md), or [A2A](docs/guides/delegate-to-a2a-remote-agent.md).
- **Operate the service** with the [DevOps guides](docs/devops/index.md), [CLI reference](docs/reference/cli-subcommands.md), and [runtime configuration](docs/reference/runtime-configuration.md).
- **Embed the .NET libraries** with [Microsoft Agent Framework or Semantic Kernel](docs/library-mode/index.md). The [package reference](docs/reference/packages.md) lists the `Vais.Agents.*` packages.

## Building and contributing

From the repository root, run the same build and test steps as [CI](.github/workflows/ci.yml).

```bash
dotnet restore Vais.Agents.sln
dotnet build Vais.Agents.sln --configuration Release --no-restore
dotnet test Vais.Agents.sln --configuration Release --no-build
```

[Contributing](CONTRIBUTING.md) · [Changelog](CHANGELOG.md) · [Security](SECURITY.md) · [Apache 2.0 license](LICENSE)
