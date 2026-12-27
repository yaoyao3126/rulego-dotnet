# Examples

C# ports of the Go programs in [`examples/`](../../examples). Each one is a .NET 10 file-based app: a single `.cs` file
that references the library with `#:project`, so there is no project file to create. Rule chain DSLs are the same as in
Go, embedded as raw string literals or kept as the same `chain_dsl.json` files.

```sh
cd examples/msg_type_switch
dotnet run msg_type_switch.cs
```

Where Go starts a message and then sleeps, the C# version awaits `OnMsgAndWaitAsync` and exits once the chain has
finished; `functions_node` and `db_client` wait one more second for their last `OnDebug` lines. Server examples stop on
Ctrl+C or SIGTERM.

| Example | Shows | Needs |
|---|---|---|
| `msg_type_switch` | routing by message type | |
| `custom_component` | writing and registering components; passing values through the message context | |
| `functions_node` | registering C# functions for `functions` nodes, `${functionName}` lookup, `OnDebug` | |
| `group_filter_node` | `groupFilter` with `allMatches` false and true, `ReloadSelf` | |
| `delay_node` | `delay` holding a message, overflow to Failure | |
| `hot_loading` | `ReloadChild` and `ReloadSelf` on a running engine | |
| `js_transform` | `jsTransform` scripts, two engines | |
| `node_config` | global properties, C# and JS user-defined functions, `${global.x}` and `${postUrl}` | |
| `call_rest_service`, `temperature_alarm` | `restApiCall` with Success/Failure branches | an HTTP service at the URL in the DSL |
| `db_client` | insert, query, update and delete with `dbClient` | MySQL with a `test.users (id, name, age)` table |
| `db_mysql_postgres` | one chain run as two engines, MySQL and PostgreSQL, with a web page on 127.0.0.1:9090 to add, list, update and delete rows in both side by side (see its README for what to test) | MySQL and/or PostgreSQL, their DSNs in `MYSQL_DSN` and `PG_DSN` |
| `ssh_node` | remote commands with `ssh` | an SSH host; edit host and credentials |
| `net_node` | sending to a TCP server with `net` | a TCP listener on 127.0.0.1:8888 |
| `mqtt_client` | publishing with `mqttClient`, then reloading to another broker | MQTT broker on 127.0.0.1:1883 (and 1885 for the second half) |
| `http_endpoint` | HTTP endpoint on :9090 with interceptors and seven routers (to chains, to components, wait for results) | |
| `web_api` | a small web API on :9090 that mixes C# handlers and chains | |
| `ui_api` | serving the component forms on `GET :9090/api/v1/components` | |
| `router` | one router shared by an MQTT and an HTTP endpoint | MQTT broker on 127.0.0.1:1883 |
| `mqtt_endpoint_example` | a chain DSL that embeds an MQTT endpoint; `client/` publishes JSON and binary data | MQTT broker on 127.0.0.1:1883 |
| `net_endpoint_example` | a chain DSL that embeds a TCP endpoint with packet splitting; `client/` sends binary commands | |
| `plugin` | loading components from a separately built assembly | `dotnet build my_plugin -o plugin` first |
| `ai_demo` | chain files, not a program: text generation, intent routing and a browser agent, loaded into the server (see its README) | the server built with `-p:WithAi=true`, an OpenAI-compatible API key; Chromium for the agent |

For the HTTP examples, send JSON with `Content-Type: application/json`; anything else arrives as TEXT, as in Go:

```sh
curl -X POST -H "Content-Type: application/json" -d '{"a":1}' http://localhost:9090/api/v1/msg2Chain4/default2
```

`net_endpoint_example/server` takes another DSL as an argument, to try the other packet modes:

```sh
cd examples/net_endpoint_example/server
dotnet run server.cs -- ../alternative_solutions/length_prefix_example.json
```

## Differences from the Go examples

- Plugins are .NET assemblies loaded into a collectible `AssemblyLoadContext`, rather than Go `-buildmode=plugin` files.
  `FilterNode` reads its blacklist from a `blacklist` setting (comma-separated) instead of an unset map, and passes
  messages on with Success.
- `router` waits for Ctrl+C; the Go program returns right after starting its endpoints.
- `net_endpoint_example/server` uses the chain's own id and prints the port from the DSL (Go prints `:8090` but
  listens on `:8088`); it also accepts the DSL path that the Go README mentions but the Go program ignores.
- `length_prefix_example.json` uses `packetMode: "length_prefix_be"` with `packetSize: 2`. Go's copy names a mode,
  `length_prefix`, that neither version has, so there every connection is dropped.
- Records serialize with camelCase names through `GoJson`, so `web_api` returns `{"id":"42","name":"test"}`, and
  `node_config`'s `getEntity` gives `{"id":"5","name":"entity name"}`.
- File-based apps disable reflection-based `System.Text.Json`, so `mqtt_endpoint_example/client` uses a
  source-generated `JsonSerializerContext`.
