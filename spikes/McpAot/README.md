# Spike: an MCP server under Native AOT, over a named pipe

Answers the design doc's open question, "Does the MCP C# SDK work under Native AOT, over a
named pipe reached through a stdio launcher?" Not part of `Norn.slnx`.

`Program.cs` is a small MCP server shaped like Huginn will be: three tools (`search_tasks`,
`get_task` with structured output, `create_task` with `DateOnly?`, enum and optional
parameters), a resource (`norn://today`), a resource template (`norn://tasks/{uid}`) and a
prompt (`plan_my_day`). It uses only `ModelContextProtocol.Core`: no generic host, no DI.

| Mode | What it stands for |
| --- | --- |
| `serve-stdio` | An MCP server on stdio, as a baseline |
| `serve-pipe <name>` | The running Norn: one pipe, current user only, a session per connection |
| `relay <name>` | `norn-mcp`: copies bytes between stdio and the pipe, knows nothing about MCP |
| `schemas` | Prints each tool's generated input schema |

`drive.ps1` is a scripted MCP client. It sends the same 17 requests every time (initialize,
the list calls, good and bad tool calls, resource reads, a prompt) and prints each response,
so builds and transports can be compared by diffing the output.

## Running

```powershell
cd spikes/McpAot
dotnet build -c Release -o out/jit
dotnet publish -c Release -r win-x64 -p:PublishAot=true -o out/aot

pwsh drive.ps1 out/aot/McpAot.exe serve-stdio > stdio.txt

Start-Process out/aot/McpAot.exe 'serve-pipe','norn-spike'
pwsh drive.ps1 out/aot/McpAot.exe relay norn-spike > pipe.txt
```

Ignore the `==` lines when diffing: they echo the request, and PowerShell hashtables don't
keep key order.

## Findings (2026-12-19, ModelContextProtocol.Core 2.5.0, .NET SDK 11.0.1)

| Build and path | Trim/AOT warnings | Responses vs JIT stdio | Session (17 requests) |
| --- | --- | --- | --- |
| JIT, stdio | n/a | baseline | ~390 ms (initialize ~310 ms) |
| JIT, pipe via relay | n/a | **identical** | |
| Native AOT, stdio | **0** | **identical** | ~95 ms (initialize ~82 ms) |
| Native AOT, pipe via relay | **0** | **identical** | ~75 ms |
| Native AOT, pipe via a relay-only exe | 0 | **identical** | ~87 ms |

- **It works under Native AOT with no workarounds.** The SDK is AOT-annotated, and
  `McpJsonUtilities.DefaultOptions` carries source-generated contracts for every protocol type.
  Unlike Ical.Net, nothing needs rooting.
- **Our own types need a `JsonSerializerContext`.** Copy `McpJsonUtilities.DefaultOptions`, put
  the app's context first in `TypeInfoResolverChain`, and pass the options as
  `SerializerOptions` to every `McpServerTool/Resource/Prompt.Create`. Then
  `Create(Delegate, ...)` works under AOT, with schemas built from the method's parameters and
  `[Description]` attributes. The SDK also ships an analyzer; the spike didn't need it.
- **The generated schemas are what a model needs.** `DateOnly?` becomes
  `{"type":["string","null"],"format":"date"}`, an enum (with `UseStringEnumConverter`) becomes
  a string `enum` with its default, and only parameters without defaults are `required`.
  `UseStructuredContent` adds `outputSchema` and `structuredContent`, identical under AOT.
- **Named pipe plus relay is transparent.** `StreamServerTransport(pipe, pipe, ...)` over a
  `NamedPipeServerStream` with `PipeOptions.CurrentUserOnly` gives responses byte-identical to
  stdio, across back-to-back sessions. When no pipe exists the relay prints "Norn isn't
  running." and exits 1. When the client closes stdin, the relay waits briefly for
  in-flight replies, then exits.
- **Size.** The standalone server exe is 13.7 MB (runtime, System.Text.Json,
  Microsoft.Extensions.AI.Abstractions, the SDK). Norn.App already carries the runtime and
  System.Text.Json, so its increase will be smaller; measure it in slice 1. A relay-only
  `norn-mcp` with no MCP reference is **1.7 MB**. Working set of the pipe server after a
  session: about 30 MB.
- **Bad arguments give the model nothing to act on.** `due: "tomorrow"` or `priority: "Urgent"`
  fails JSON binding, and the client gets only "An error occurred invoking 'create_task'."
  An `McpException` thrown by the tool does reach the client ("No task with UID nope.").
  So Huginn's tools should take loosely typed input where a model is likely to stray
  (dates, enums), check it themselves, and throw `McpException` with a useful message.
- **Text results are escaped twice.** The default encoder turns `'` into `'` inside the
  serialized result, which the protocol layer escapes again (`\\u0027`). It's harmless but costs
  tokens; use `JavaScriptEncoder.UnsafeRelaxedJsonEscaping` for result serialization.
- Pitfall: after a forced uninstall of the Windows ADK, the AOT link failed with
  `LNK1104: cannot open file 'ucrt.lib'`. The uninstall removed the shared `KitsRoot10`
  registry value and the `Windows Kits\10\Include` folder, so vcvars couldn't find the UCRT.
  Repairing the Windows SDK fixed it.
