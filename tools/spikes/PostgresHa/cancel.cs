#!/usr/bin/env dotnet
#:package Npgsql
#:property TreatWarningsAsErrors=false
#:property RunAnalyzers=false
#:property PublishAot=false
// What Npgsql says when a commit waits for a standby that is not there and somebody gives up waiting (ADR-006 §4.4).
// A PostgreSQL server of its own on port 55432, without a password:
//   docker run --rm -e POSTGRES_HOST_AUTH_METHOD=trust -p 127.0.0.1:55432:5432 <TIMESCALEDB_IMAGE of deploy/versions.env>
//   dotnet run tools/spikes/PostgresHa/cancel.cs
using Npgsql;
var cs = "Host=127.0.0.1;Port=55432;Username=postgres;Database=postgres;Pooling=false";
await using (var a = new NpgsqlConnection(cs)) { await a.OpenAsync();
  foreach (var q in new[]{"SET synchronous_commit=local","CREATE TABLE IF NOT EXISTS t(n text)","ALTER SYSTEM SET synchronous_standby_names='nobody'","SELECT pg_reload_conf()"}) { await using var c=new NpgsqlCommand(q,a); await c.ExecuteNonQueryAsync(); } }
await Task.Delay(500);
async Task Try(string name, Func<NpgsqlConnection, Task> f) {
  await using var c = new NpgsqlConnection(cs); await c.OpenAsync(); string notice=""; c.Notice += (_, e) => notice = e.Notice.MessageText; string r;
  var t=System.Diagnostics.Stopwatch.StartNew();
  try { await f(c); r = "ANSWERED AS SUCCESS"; } catch (Exception e) { r = e.GetType().Name + ": " + e.Message + " <- " + e.InnerException?.GetType().Name; }
  long rows; await using (var d = new NpgsqlConnection(cs)) { await d.OpenAsync(); rows = (long)(await new NpgsqlCommand($"SELECT count(*) FROM t WHERE n='{name}'", d).ExecuteScalarAsync())!; }
  Console.WriteLine($"{name} | {t.Elapsed.TotalSeconds:F1} s | {r} | notice: {notice} | rows visible: {rows}"); }
await Try("command timeout", async c => { await using var q = new NpgsqlCommand("INSERT INTO t VALUES ('command timeout')", c) { CommandTimeout = 2 }; await q.ExecuteNonQueryAsync(); });
await Try("cancellation token", async c => { using var ct = new CancellationTokenSource(2000); await using var q = new NpgsqlCommand("INSERT INTO t VALUES ('cancellation token')", c); await q.ExecuteNonQueryAsync(ct.Token); });
await Try("commit, token", async c => { using var ct = new CancellationTokenSource(2000); await using var tx = await c.BeginTransactionAsync(); await using var q = new NpgsqlCommand("INSERT INTO t VALUES ('commit, token')", c, tx); await q.ExecuteNonQueryAsync(); await tx.CommitAsync(ct.Token); });
await Try("pg_cancel_backend", async c => { _ = Task.Run(async () => { await Task.Delay(2000); await using var d = new NpgsqlConnection(cs); await d.OpenAsync(); await new NpgsqlCommand($"SELECT pg_cancel_backend({c.ProcessID})", d).ExecuteNonQueryAsync(); }); await using var q = new NpgsqlCommand("INSERT INTO t VALUES ('pg_cancel_backend')", c); await q.ExecuteNonQueryAsync(); });
await Try("statement_timeout", async c => { await new NpgsqlCommand("SET statement_timeout='2s'", c).ExecuteNonQueryAsync(); await using var q = new NpgsqlCommand("INSERT INTO t VALUES ('statement_timeout')", c); await q.ExecuteNonQueryAsync(); });
await Try("pg_terminate_backend", async c => { _ = Task.Run(async () => { await Task.Delay(2000); await using var d = new NpgsqlConnection(cs); await d.OpenAsync(); await new NpgsqlCommand($"SELECT pg_terminate_backend({c.ProcessID})", d).ExecuteNonQueryAsync(); }); await using var q = new NpgsqlCommand("INSERT INTO t VALUES ('pg_terminate_backend')", c); await q.ExecuteNonQueryAsync(); });
