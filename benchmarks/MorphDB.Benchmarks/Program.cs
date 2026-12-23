using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Npgsql;

// The same rows, the same work, on one PostgreSQL: once as SQL an application would send (pooled, prepared), once through
// MorphDB's REST API. Each pair runs in alternation, so a slower minute of the machine falls on both.
//   dotnet run -c Release --project benchmarks/MorphDB.Benchmarks -- <service url> <connection string> [rows] [seconds] [clients]
if (args.Length < 2)
{
    Console.Error.WriteLine("usage: <service url> <connection string of a database for the plain table> [rows=100000] [seconds=4] [clients=8]");
    return 2;
}

var rows = args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : 100_000;
var seconds = args.Length > 3 ? double.Parse(args[3], CultureInfo.InvariantCulture) : 4;
var clients = args.Length > 4 ? int.Parse(args[4], CultureInfo.InvariantCulture) : 8;
const int Rounds = 3;
const int BatchRows = 500;
const int Grades = 1_000;

await using var sql = new NpgsqlDataSourceBuilder(args[1] + ";Max Auto Prepare=20;Auto Prepare Min Usages=1").Build();
using var http = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = clients }) { BaseAddress = new Uri(args[0].TrimEnd('/') + "/") };

var project = (await SendAsync(HttpMethod.Post, "api/projects", new { name = "bench" + Guid.NewGuid().ToString("N")[..8] })).GetProperty("id").GetString()!;
http.DefaultRequestHeaders.Add("X-Project-Id", project);

// One table each: text, a number, a grade a thousand rows deep in the index, a time.
await SendAsync(HttpMethod.Post, "api/schema/tables", new
{
    name = "orders",
    columns = new object[]
    {
        new { name = "customer", type = "text", nullable = false },
        new { name = "grade", type = "text", nullable = false, indexed = true },
        new { name = "amount", type = "integer", nullable = false },
        new { name = "note", type = "text" },
    },
});
await ExecuteAsync("""
    DROP TABLE IF EXISTS bench_orders;
    CREATE TABLE bench_orders (id uuid PRIMARY KEY DEFAULT gen_random_uuid(), customer text NOT NULL, grade text NOT NULL, amount bigint NOT NULL, note text);
    CREATE INDEX ON bench_orders (grade);
    """);

var random = new Random(1);
object Row() => new { customer = $"customer {random.Next(10_000)}", grade = $"g{random.Next(Grades)}", amount = random.Next(1_000_000), note = "as agreed on the phone" };
for (var loaded = 0; loaded < rows; loaded += 1_000)
{
    var batch = Enumerable.Range(0, 1_000).Select(_ => Row()).ToList();
    await SendAsync(HttpMethod.Post, "api/batch/data/orders/insert", batch);
    await InsertAsync(JsonSerializer.Serialize(batch));
}

await ExecuteAsync("ANALYZE");
var morphIds = new List<string>();
for (var page = 1; page <= 5; page++)
{
    var list = await SendAsync(HttpMethod.Get, $"api/data/orders?pageSize=1000&page={page * Math.Max(1, rows / 5_000)}", null);
    morphIds.AddRange(list.GetProperty("data").EnumerateArray().Select(r => r.GetProperty("id").GetString()!));
}

var plainIds = new List<Guid>();
await using (var command = sql.CreateCommand("SELECT id FROM bench_orders ORDER BY random() LIMIT 5000"))
await using (var reader = await command.ExecuteReaderAsync())
{
    while (await reader.ReadAsync())
    {
        plainIds.Add(reader.GetGuid(0));
    }
}

var oneRow = JsonSerializer.Serialize(new { customer = "customer 1", grade = "g1", amount = 5, note = "as agreed on the phone" });
var manyRows = JsonSerializer.Serialize(Enumerable.Range(0, BatchRows).Select(_ => Row()));

var work = new (string Name, Func<int, Task> Direct, Func<int, Task> Morph)[]
{
    ("read one row by its id",
        async i =>
        {
            await using var command = sql.CreateCommand("SELECT * FROM bench_orders WHERE id = $1");
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = plainIds[i % plainIds.Count] });
            await DrainAsync(command, 1);
        },
        i => GetAsync($"api/data/orders/{morphIds[i % morphIds.Count]}")),
    ("list 20 of about " + (rows / Grades) + " rows, filtered and sorted",
        async i =>
        {
            await using var command = sql.CreateCommand("SELECT * FROM bench_orders WHERE grade = $1 ORDER BY amount DESC, id LIMIT 21");
            command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = $"g{i % Grades}" });
            await DrainAsync(command, 0);
        },
        i => GetAsync($"api/data/orders?filter=grade:eq:g{i % Grades}&orderBy=amount:desc&pageSize=20")),
    ("write one row",
        async _ =>
        {
            await using var command = sql.CreateCommand("INSERT INTO bench_orders (customer, grade, amount, note) VALUES ($1, $2, $3, $4) RETURNING *");
            command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = "customer 1" });
            command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = "g1" });
            command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = 5 });
            command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = "as agreed on the phone" });
            await DrainAsync(command, 1);
        },
        _ => PostAsync("api/data/orders", oneRow)),
    ($"write {BatchRows} rows together", _ => InsertAsync(manyRows), _ => PostAsync("api/batch/data/orders/insert", manyRows)),
};

Console.WriteLine($"{rows:N0} rows · {clients} clients · {Rounds} rounds of {seconds:0.#} s each way, in alternation");
Console.WriteLine();
Console.WriteLine("| work | direct SQL: per second · p50 · p95 | MorphDB: per second · p50 · p95 | throughput | p50 added |");
Console.WriteLine("|---|---|---|---|---|");

// What an HTTP request to the same process costs before any database work.
await RunAsync(clients, 1, _ => GetAsync("health/live"));
var floor = Summary.Of([await RunAsync(clients, seconds, _ => GetAsync("health/live"))]);
foreach (var (name, direct, morph) in work)
{
    await RunAsync(clients, 1, direct);
    await RunAsync(clients, 1, morph);
    List<Run> plain = [], through = [];
    for (var round = 0; round < Rounds; round++)
    {
        plain.Add(await RunAsync(clients, seconds, direct));
        through.Add(await RunAsync(clients, seconds, morph));
    }

    Print(name, Summary.Of(plain), Summary.Of(through));
}

// A column is added by one client, over the tables as the writes above left them.
var added = 0;
List<double> plainAdds = [], morphAdds = [];
for (; added < 30; added++)
{
    plainAdds.Add(await TimedAsync(() => ExecuteAsync($"ALTER TABLE bench_orders ADD COLUMN extra{added} text")));
    morphAdds.Add(await TimedAsync(() => SendAsync(HttpMethod.Post, "api/schema/tables/orders/columns", new { name = $"extra{added}", type = "text" })));
}

Print("add a column (one client)", Summary.Of([new Run(plainAdds, plainAdds.Sum() / 1_000)]), Summary.Of([new Run(morphAdds, morphAdds.Sum() / 1_000)]));
Console.WriteLine();
Console.WriteLine($"An HTTP request to the service that reads no database: {floor}.");
await SendAsync(HttpMethod.Delete, $"api/projects/{project}", null);
await ExecuteAsync("DROP TABLE bench_orders");
return 0;

static void Print(string name, Summary direct, Summary morph) => Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
    $"| {name} | {direct} | {morph} | {morph.PerSecond / direct.PerSecond:0.00}× | {morph.P50 - direct.P50:0.00} ms |"));

static async Task<double> TimedAsync(Func<Task> act)
{
    var started = Stopwatch.GetTimestamp();
    await act();
    return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
}

static async Task<Run> RunAsync(int clients, double seconds, Func<int, Task> act)
{
    var next = -1;
    var clock = Stopwatch.StartNew();
    var all = await Task.WhenAll(Enumerable.Range(0, clients).Select(_ => Task.Run(async () =>
    {
        var took = new List<double>();
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            var i = Interlocked.Increment(ref next);
            took.Add(await TimedAsync(() => act(i)));
        }

        return took;
    })));
    return new Run([.. all.SelectMany(t => t)], clock.Elapsed.TotalSeconds);
}

async Task ExecuteAsync(string text)
{
    await using var command = sql.CreateCommand(text);
    await command.ExecuteNonQueryAsync();
}

async Task InsertAsync(string json)
{
    await using var command = sql.CreateCommand("INSERT INTO bench_orders (customer, grade, amount, note) SELECT customer, grade, amount, note FROM json_populate_recordset(null::bench_orders, $1::json) RETURNING *");
    command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = json });
    await DrainAsync(command, 1);
}

static async Task DrainAsync(NpgsqlCommand command, int atLeast)
{
    await using var reader = await command.ExecuteReaderAsync();
    var read = 0;
    var values = new object[reader.FieldCount];
    while (await reader.ReadAsync())
    {
        reader.GetValues(values);
        read++;
    }

    if (read < atLeast)
    {
        throw new InvalidOperationException($"{read} rows where at least {atLeast} were expected.");
    }
}

async Task GetAsync(string path)
{
    using var response = await http.GetAsync(path);
    await ReadAsync(response);
}

async Task PostAsync(string path, string json)
{
    using var content = new StringContent(json, Encoding.UTF8, "application/json");
    using var response = await http.PostAsync(path, content);
    await ReadAsync(response);
}

static async Task<byte[]> ReadAsync(HttpResponseMessage response)
{
    var body = await response.Content.ReadAsByteArrayAsync();
    return response.IsSuccessStatusCode ? body
        : throw new InvalidOperationException($"{response.RequestMessage!.RequestUri!.PathAndQuery} answered {(int)response.StatusCode}: {Encoding.UTF8.GetString(body)}");
}

async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body)
{
    using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
    using var response = await http.SendAsync(request);
    var read = await ReadAsync(response);
    return read.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(read);
}

/// <summary>How long each piece of work took in one run, in milliseconds, and how long the run was.</summary>
internal sealed record Run(List<double> Took, double Seconds);

/// <summary>Runs read together: work done per second, the middle and the 95th-percentile time, and how far the runs' throughputs lay apart.</summary>
internal sealed record Summary(double PerSecond, double P50, double P95, double Slowest, double Fastest)
{
    public static Summary Of(List<Run> runs)
    {
        var took = runs.SelectMany(r => r.Took).Order().ToList();
        var rates = runs.ConvertAll(r => r.Took.Count / r.Seconds);
        return new Summary(took.Count / runs.Sum(r => r.Seconds), took[took.Count / 2], took[(int)(took.Count * 0.95)], rates.Min(), rates.Max());
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"{PerSecond:N0}{(Fastest > Slowest ? $" ({Slowest:N0}–{Fastest:N0})" : "")} · {P50:0.00} ms · {P95:0.00} ms");
}
