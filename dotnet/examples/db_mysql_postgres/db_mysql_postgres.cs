#:project ../../src/RuleGo/RuleGo.csproj
// One rule chain, two databases: the same dbClient nodes add, list, update and delete rows in MySQL and in PostgreSQL.
// Only the driver and DSN differ, passed to each engine as ${global.driver} and ${global.dsn}.
// Open http://127.0.0.1:9090/ for a page that works both side by side. Stop with Ctrl+C.
//
//   MYSQL_DSN='root:secret@tcp(127.0.0.1:3306)/test' \
//   PG_DSN='postgres://postgres:secret@127.0.0.1:5432/test?sslmode=disable' \
//   dotnet run db_mysql_postgres.cs
//
// Set one or both; a database without a DSN is left out. The chain creates a demo_users table if there is none.
using System.Runtime.InteropServices;
using System.Text;
using RuleGo;
using RuleGo.Endpoints;
using RuleGo.Endpoints.Rest;
using RuleGo.Types;

(string Name, string Driver, string EnvVar)[] databases = [("mysql", "mysql", "MYSQL_DSN"), ("postgres", "postgres", "PG_DSN")];
var configured = new HashSet<string>();
foreach (var (name, driver, envVar) in databases)
{
    var dsn = Environment.GetEnvironmentVariable(envVar) ?? "";
    if (dsn.Length == 0) { Console.WriteLine($"{envVar} not set: {name} left out"); continue; }
    var config = Rules.NewConfig();
    config.Properties["driver"] = driver;
    config.Properties["dsn"] = dsn;
    Rules.New(name, ChainJson, Options.WithConfig(config));
    configured.Add(name);
}

var restEndpoint = (IHttpEndpoint)EndpointRegistry.Default.New(RestEndpoint.TypeName, Rules.NewConfig(), new Configuration { ["server"] = "127.0.0.1:9090" });

var page = new Router().From("/").Process((router, exchange) =>
{
    exchange.Out.SetHeader("Content-Type", "text/html; charset=utf-8");
    exchange.Out.SetBody(Encoding.UTF8.GetBytes(Page));
    return true;
}).End();

// POST /api/{mysql|postgres}/{init|add|list|update|delete}: the operation becomes the message type, which the chain
// switches on. Waits for the chain and returns the rows, or {"rowsAffected":n} for statements that change data.
var api = new Router().From("/api/:db/:op").Process((router, exchange) =>
{
    var db = exchange.In.GetMsg()!.Metadata.GetValue("db");
    if (configured.Contains(db)) return true;
    exchange.Out.SetStatusCode(404);
    exchange.Out.SetBody(Encoding.UTF8.GetBytes($"{db} is not configured"));
    return false;
}).Transform((router, exchange) =>
{
    var msg = exchange.In.GetMsg()!;
    msg.Type = msg.Metadata.GetValue("op");
    return true;
}).To("chain:${db}").Wait().Process((router, exchange) =>
{
    if (exchange.Out.Error is { } err)
    {
        exchange.Out.SetStatusCode(400);
        exchange.Out.SetBody(Encoding.UTF8.GetBytes(err.Message));
        return true;
    }
    var msg = exchange.Out.GetMsg()!;
    var rows = msg.Metadata.GetValue("rowsAffected");
    exchange.Out.SetHeader("Content-Type", "application/json");
    exchange.Out.SetBody(Encoding.UTF8.GetBytes(rows.Length > 0 ? $$"""{"rowsAffected":{{rows}}}""" : msg.GetData()));
    return true;
}).End();

restEndpoint.Map("GET", page);
restEndpoint.Map("POST", api);
await restEndpoint.StartAsync();
Console.WriteLine($"databases: {string.Join(", ", configured)}; open http://127.0.0.1:9090/ and press Ctrl+C to stop");

var stop = new TaskCompletionSource();
using (PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; stop.TrySetResult(); }))
using (PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.TrySetResult(); }))
    await stop.Task;
restEndpoint.Destroy();

partial class Program
{
    const string ChainJson = """
        {
          "ruleChain": { "id": "users", "name": "demo_users CRUD", "root": true },
          "metadata": {
            "nodes": [
              { "id": "switch", "type": "msgTypeSwitch", "name": "by operation" },
              {
                "id": "init", "type": "dbClient", "name": "create table",
                "configuration": {
                  "driverName": "${global.driver}", "dsn": "${global.dsn}",
                  "sql": "create table if not exists demo_users (id integer primary key, name varchar(50), age integer)"
                }
              },
              {
                "id": "add", "type": "dbClient", "name": "insert a row",
                "configuration": {
                  "driverName": "${global.driver}", "dsn": "${global.dsn}",
                  "sql": "insert into demo_users (id, name, age) values (?, ?, ?)",
                  "params": ["${msg.id}", "${msg.name}", "${msg.age}"]
                }
              },
              {
                "id": "list", "type": "dbClient", "name": "select all rows",
                "configuration": {
                  "driverName": "${global.driver}", "dsn": "${global.dsn}",
                  "sql": "select * from demo_users order by id"
                }
              },
              {
                "id": "update", "type": "dbClient", "name": "update the age",
                "configuration": {
                  "driverName": "${global.driver}", "dsn": "${global.dsn}",
                  "sql": "update demo_users set age = ? where id = ?",
                  "params": ["${msg.age}", "${msg.id}"]
                }
              },
              {
                "id": "delete", "type": "dbClient", "name": "delete a row",
                "configuration": {
                  "driverName": "${global.driver}", "dsn": "${global.dsn}",
                  "sql": "delete from demo_users where id = ?",
                  "params": ["${msg.id}"]
                }
              }
            ],
            "connections": [
              { "fromId": "switch", "toId": "init", "type": "init" },
              { "fromId": "switch", "toId": "add", "type": "add" },
              { "fromId": "switch", "toId": "list", "type": "list" },
              { "fromId": "switch", "toId": "update", "type": "update" },
              { "fromId": "switch", "toId": "delete", "type": "delete" }
            ]
          }
        }
        """;

    const string Page = """
        <!DOCTYPE html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <title>RuleGo: one chain, MySQL and PostgreSQL</title>
        <style>
          body { font-family: system-ui, sans-serif; margin: 2rem; color: #222; }
          main { display: flex; gap: 2rem; flex-wrap: wrap; }
          section { flex: 1; min-width: 22rem; border: 1px solid #ccc; border-radius: 6px; padding: 1rem; }
          h2 { margin-top: 0; }
          table { border-collapse: collapse; width: 100%; margin: .75rem 0; }
          th, td { border-bottom: 1px solid #eee; padding: .3rem .5rem; text-align: left; }
          input { width: 5rem; }
          input[name=name] { width: 8rem; }
          .status { font-family: ui-monospace, monospace; font-size: .85rem; color: #555; min-height: 1.2em; }
          .error { color: #b00020; }
        </style>
        </head>
        <body>
        <h1>One rule chain, two databases</h1>
        <p>Each panel sends the same requests to the same chain; only the driver and DSN differ.</p>
        <main>
          <section data-db="mysql"><h2>MySQL</h2></section>
          <section data-db="postgres"><h2>PostgreSQL</h2></section>
        </main>
        <template id="panel">
          <form>
            <input name="id" type="number" placeholder="id" required>
            <input name="name" placeholder="name" required>
            <input name="age" type="number" placeholder="age" required>
            <button>Add</button>
          </form>
          <table><thead><tr><th>id</th><th>name</th><th>age</th><th></th></tr></thead><tbody></tbody></table>
          <div class="status"></div>
        </template>
        <script>
        async function call(db, op, body = {}) {
          const r = await fetch(`/api/${db}/${op}`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
          const text = await r.text();
          if (!r.ok) throw new Error(text || r.statusText);
          return text ? JSON.parse(text) : null;
        }
        for (const section of document.querySelectorAll('section')) {
          const db = section.dataset.db;
          section.append(document.getElementById('panel').content.cloneNode(true));
          const tbody = section.querySelector('tbody'), status = section.querySelector('.status');
          const show = (text, error = false) => { status.textContent = text; status.classList.toggle('error', error); };
          async function run(op, body, label) {
            try {
              const result = await call(db, op, body);
              if (label) show(`${label}: ${JSON.stringify(result)}`);
              await refresh();
            } catch (e) { show(`${op} failed: ${e.message}`, true); }
          }
          async function refresh() {
            const rows = await call(db, 'list');
            tbody.replaceChildren(...rows.map(row => {
              const tr = document.createElement('tr');
              tr.innerHTML = '<td></td><td></td><td></td><td><button data-op="older">age +1</button> <button data-op="delete">delete</button></td>';
              [row.id, row.name, row.age].forEach((v, i) => tr.cells[i].textContent = v);
              tr.querySelector('[data-op=older]').onclick = () => run('update', { id: row.id, age: row.age + 1 }, `update id ${row.id}`);
              tr.querySelector('[data-op=delete]').onclick = () => run('delete', { id: row.id }, `delete id ${row.id}`);
              return tr;
            }));
          }
          section.querySelector('form').onsubmit = e => {
            e.preventDefault();
            const f = e.target, v = n => f.elements[n].value;
            run('add', { id: Number(v('id')), name: v('name'), age: Number(v('age')) }, `add id ${v('id')}`);
            f.reset();
          };
          call(db, 'init').then(refresh).catch(e => show(e.message, true));
        }
        </script>
        </body>
        </html>
        """;
}
