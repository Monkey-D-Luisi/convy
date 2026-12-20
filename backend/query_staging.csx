#r "nuget: Npgsql, 9.0.3"
using Npgsql;

var password = Environment.GetEnvironmentVariable("CONVY_STAGING_DB_PASSWORD");
if (string.IsNullOrWhiteSpace(password))
    throw new InvalidOperationException("Set CONVY_STAGING_DB_PASSWORD in the local process before running this diagnostic.");

var cs = new NpgsqlConnectionStringBuilder
{
    Host = "localhost",
    Port = 5433,
    Database = "convy",
    Username = "convy",
    Password = password,
    PersistSecurityInfo = false
}.ConnectionString;
var conn = new NpgsqlConnection(cs);
conn.Open();

Console.WriteLine("=== USERS (last 5) ===");
using (var cmd = new NpgsqlCommand("SELECT id, created_at FROM users ORDER BY created_at DESC LIMIT 5", conn))
using (var r = cmd.ExecuteReader())
{
    while (r.Read())
        Console.WriteLine($"{r[0]} | {r[1]}");
}

Console.WriteLine("\n=== HOUSEHOLDS ===");
using (var cmd = new NpgsqlCommand("SELECT id, name, created_by, created_at FROM households ORDER BY created_at DESC LIMIT 5", conn))
using (var r = cmd.ExecuteReader())
{
    while (r.Read())
        Console.WriteLine($"{r[0]} | {r[1]} | {r[2]} | {r[3]}");
}

Console.WriteLine("\n=== HOUSEHOLD MEMBERSHIPS ===");
using (var cmd = new NpgsqlCommand("SELECT hm.id, hm.household_id, hm.user_id, hm.role, hm.joined_at FROM household_memberships hm ORDER BY hm.joined_at DESC LIMIT 10", conn))
using (var r = cmd.ExecuteReader())
{
    while (r.Read())
        Console.WriteLine($"{r[0]} | {r[1]} | {r[2]} | {r[3]} | {r[4]}");
}

Console.WriteLine("\n=== INVITES ===");
using (var cmd = new NpgsqlCommand("SELECT id, household_id, created_by, expires_at, used_at, used_by, revoked_at FROM invites ORDER BY created_at DESC LIMIT 5", conn))
using (var r = cmd.ExecuteReader())
{
    while (r.Read())
        Console.WriteLine($"{r[0]} | {r[1]} | {r[2]} | {r[3]} | {r[4]} | {r[5]} | {r[6]}");
}
