# AnthropicCertification

A .NET 11 / ASP.NET Core / .NET Aspire sample app for working through Claude and LLM concepts. It has two pages:

- **LLM** (landing page)
  - **Build your own LLM**: an interactive lab that trains a small language model on your own CPU, step by step, and lets you test it.
  - **Chat with Claude**: a plain chat on your signed-in Claude Code CLI account.
- **Architect Foundation**: runnable samples (agents, tool calling, RAG, MCP) built on Microsoft Agent Framework, with a "behind the scenes" trace.

## Build your own LLM

The lab walks through six steps: pick a text, turn it into tokens, build an empty model, teach it, test it, compare experiments.
You choose one of three designs and see how each learns the same text:

| Model | What it is | Validation loss on the built-in text | Fact quiz |
|---|---|---|---|
| Counting table | tally of which letter follows which, no neural network | 1.71 | 0/12 |
| Neural bigram | the same table learned by gradient descent | 1.71 | 0/12 |
| Tiny transformer | 2 blocks, 4 attention heads, about 107k parameters | 0.33 after 600 steps (about 16 s on a laptop CPU) | 11/12 |

A random guesser scores 3.37 (ln 29). The model code is the small class library
[`AnthropicCertification.MiniLlm`](AnthropicCertification.MiniLlm), written with [TorchSharp](https://github.com/dotnet/TorchSharp)
(the open-source .NET binding of libtorch). Nothing here calls Claude or leaves your machine.

## Projects

| Project | Role |
|---|---|
| `AnthropicCertification.MiniLlm` | tokenizer, corpus generator, the three models, training loop |
| `AnthropicCertification.API` | ASP.NET Core API: lab endpoints (`api/llm-lab`), Claude CLI sign-in and chat, Architect samples |
| `AnthopicCertification.UI` | MVC front end; proxies the browser's calls to the API |
| `AnthropicCertification` | .NET Aspire AppHost that starts the API and then the UI |

## Run it

Requires the .NET 11 SDK. The Claude features additionally need the [Claude Code CLI](https://claude.com/claude-code) signed in; the lab does not.

With Aspire:

```
dotnet run --project AnthropicCertification
```

Or start the two apps yourself (the UI finds the API through `Api:BaseUrl`, or the `services__anthropiccertification-api__http__0` variable):

```
dotnet run --project AnthropicCertification.API --launch-profile http     # http://localhost:5291
dotnet run --project AnthopicCertification.UI --launch-profile http       # http://localhost:5037
```

Then open the UI and use the **LLM** tab.
