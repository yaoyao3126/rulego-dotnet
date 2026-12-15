# One rule chain, MySQL and PostgreSQL

`db_mysql_postgres.cs` loads the same chain twice, as engine `mysql` and engine `postgres`. Only the driver and DSN differ,
passed to each engine as `${global.driver}` and `${global.dsn}`; the SQL is the same for both. A web page shows the two
side by side.

## The chain

A `msgTypeSwitch` sends each request to one of five `dbClient` nodes, by operation:

| Operation | SQL |
|---|---|
| `init` | `create table if not exists demo_users (id integer primary key, name varchar(50), age integer)` |
| `add` | `insert into demo_users (id, name, age) values (?, ?, ?)` |
| `list` | `select * from demo_users order by id` |
| `update` | `update demo_users set age = ? where id = ?` |
| `delete` | `delete from demo_users where id = ?` |

`?` placeholders work on PostgreSQL too: `dbClient` rewrites them to `$1, $2, …` for it.

`POST /api/{mysql|postgres}/{operation}` with a JSON body runs the operation, waits for the chain and returns the rows
for `list`, `{"rowsAffected":n}` for the others, or the database's error with status 400. `GET /` serves the page.

## Running it

Set the DSN of one or both databases; one without a DSN is left out.

```sh
cd examples/db_mysql_postgres
MYSQL_DSN='root:<password>@tcp(127.0.0.1:3306)/test' \
PG_DSN='postgres://postgres:<password>@127.0.0.1:5432/test?sslmode=disable' \
dotnet run db_mysql_postgres.cs
```

Then open `http://127.0.0.1:9090/`. The server listens on 127.0.0.1 only. Stop it with Ctrl+C. Each panel creates the
`demo_users` table on load if it isn't there, and the rows stay in the databases afterwards.

## What to test

| # | Do this | Expected |
|---|---|---|
| 1 | Open the page | Both panels load with no red text; existing rows are listed |
| 2 | Fill in id, name and age in a panel and click **Add** | The row appears; the status line shows `add id …: {"rowsAffected":1}` |
| 3 | Click **age +1** on a row | The age goes up by one; status `update id …: {"rowsAffected":1}` |
| 4 | Click **delete** on a row | The row disappears; status `delete id …: {"rowsAffected":1}` |
| 5 | Add an id that is already there | The database's own error in red. MySQL: `Duplicate entry '1' for key 'demo_users.PRIMARY'`; PostgreSQL: `23505: duplicate key value violates unique constraint "demo_users_pkey"` |
| 6 | Reload the page | The rows are still there, read back from the databases |
| 7 | Start it without `PG_DSN` (or `MYSQL_DSN`) | That panel shows `postgres is not configured` (or `mysql is not configured`) in red; the console says it was left out |
| 8 | `curl -X POST -H "Content-Type: application/json" -d '{}' http://127.0.0.1:9090/api/postgres/list` | The rows as JSON, e.g. `[{"age":53,"id":2,"name":"Dave"}]` |
