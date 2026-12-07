# RuleGo for .NET 10

A .NET 10 / C# 14 rewrite of [RuleGo](https://github.com/rulego/rulego), with an ASP.NET Core server modelled on
[rulego-server](https://github.com/rulego/rulego-server). Rule chain DSL files work unchanged.

| Path | Content |
|---|---|
| `src/RuleGo` | engine, components, endpoints |
| `src/RuleGo.Server` | management API, MCP, UI hosting |
| `ui` | rulego-server's Vue UI |
| `examples` | the Go `examples/` as .NET 10 file-based apps (`dotnet run x.cs`) |
| `docs/FEATURES.zh.md` | feature inventory, Go to .NET |
| `docs/PROGRESS.md` | test results, what is not verified, differences from Go |

## Library
```csharp
using RuleGo;
using RuleGo.Types;

var engine = Rules.New("chain1", File.ReadAllText("chain1.json"));
var msg = RuleMsg.New("TELEMETRY", DataTypes.Json, null, """{"temperature":41}""");
await engine.OnMsgAndWaitAsync(msg, Options.OnEnd((ctx, m, err, relation) => Console.WriteLine($"{relation}: {m.GetData()}")));
```

## Server
```sh
cd ui && npm ci && npx vite build --base=/ui/ && cd ..
dotnet publish src/RuleGo.Server -c Release -o out
dotnet out/rulego-server.dll -c config.conf     # resource_mapping = /ui/*filepath=<path to ui/dist>
```
Set `require_auth = true` before listening on anything but localhost. Without configured users, generated credentials
are written to `{data_dir}/secrets.json`.

On Linux without libicu, set `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`.

## License
RuleGo is Apache 2.0. rulego-server, including `ui`, is under a modified Apache 2.0 license (`ui/LICENSE`): running it as a
multi-tenant service needs written authorization, and the UI's logo and copyright notices must stay.
