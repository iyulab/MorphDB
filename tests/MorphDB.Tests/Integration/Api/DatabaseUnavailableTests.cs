using System.Net;
using System.Net.Http.Json;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MorphDB.Service.Models.Api;
using MorphDB.Tests.Fixtures;
using Npgsql;

namespace MorphDB.Tests.Integration.Api;

/// <summary>
/// A service whose database is not there answers that it is unavailable — on every door the same way.
/// A `500` tells a caller the service is broken, and the transaction door used to answer `400` with the
/// driver's message, as if the request were at fault.
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public class DatabaseUnavailableTests(ApiIntegrationFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    [Fact]
    public async Task Every_door_answers_503_while_the_database_cannot_be_reached()
    {
        // A table made while the database is there, so the doors below fail for its absence alone.
        using var direct = fixture.Api.CreateClientWithProject(fixture.Api.ProjectId);
        var table = $"gone_{Guid.NewGuid():N}"[..30];
        (await direct.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns = [new CreateColumnApiRequest { Name = "code", Type = "text" }],
        }, Ct)).EnsureSuccessStatusCode();

        // The same service, reaching the database through a relay that is then taken away: connections it
        // already holds are cut and new ones are refused, as when the database goes down under a running service.
        var real = new NpgsqlConnectionStringBuilder(fixture.Postgres.ConnectionString);
        await using var relay = new Relay(real.Host!, real.Port);
        await using var host = fixture.Api.Derive(services =>
        {
            var builder = new NpgsqlDataSourceBuilder(new NpgsqlConnectionStringBuilder(fixture.Postgres.ConnectionString)
            {
                Host = "127.0.0.1",
                Port = relay.Port,
                Timeout = 3,
            }.ConnectionString);
            builder.EnableDynamicJson();
            services.RemoveAll<NpgsqlDataSource>();
            services.AddSingleton(builder.Build());
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Project-Id", fixture.Api.ProjectId.ToString());
        (await client.GetAsync($"/api/data/{table}", Ct)).EnsureSuccessStatusCode();
        (await client.PostAsync($"/api/data/{table}", Json("""{"code":"before"}"""), Ct)).EnsureSuccessStatusCode();

        await relay.DisposeAsync();

        var doors = new (string Name, Func<Task<HttpResponseMessage>> Call)[]
        {
            ("list", () => client.GetAsync($"/api/data/{table}", Ct)),
            ("insert", () => client.PostAsync($"/api/data/{table}", Json("""{"code":"a"}"""), Ct)),
            ("batch insert", () => client.PostAsync($"/api/batch/data/{table}/insert", Json("""[{"code":"a"}]"""), Ct)),
            ("transaction", () => client.PostAsync("/api/batch/transaction", Json("{\"operations\":[{\"method\":\"INSERT\",\"table\":\"" + table + "\",\"data\":{\"code\":\"a\"}}]}"), Ct)),
            ("odata list", () => client.GetAsync($"/odata/{table}", Ct)),
            ("update by filter", () => client.PatchAsync($"/api/batch/data/{table}", Json("""{"data":{"code":"b"},"filter":["code:eq:before"]}"""), Ct)),
        };

        var failures = new List<string>();
        foreach (var (name, call) in doors)
        {
            using var response = await call();
            var body = await response.Content.ReadAsStringAsync(Ct);
            if (response.StatusCode != HttpStatusCode.ServiceUnavailable || !body.Contains("DATABASE_UNAVAILABLE", StringComparison.Ordinal)
                || body.Contains("127.0.0.1", StringComparison.Ordinal))
            {
                failures.Add($"{name}: {(int)response.StatusCode} {body}");
            }
        }

        failures.Should().BeEmpty("a database that is not there is said the same way on every door, without the driver's words");
    }

    /// <summary>Forwards TCP connections to one address until disposed, then cuts them all and listens no more.</summary>
    private sealed class Relay : IAsyncDisposable
    {
        private readonly System.Net.Sockets.TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly List<System.Net.Sockets.TcpClient> _open = [];
        private readonly Task _accepting;

        public Relay(string host, int port)
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _accepting = AcceptAsync(host, port);
        }

        public int Port { get; }

        private async Task AcceptAsync(string host, int port)
        {
            try
            {
                while (true)
                {
                    var near = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var far = new System.Net.Sockets.TcpClient();
                    await far.ConnectAsync(host, port, _stop.Token);
                    lock (_open)
                    {
                        _open.Add(near);
                        _open.Add(far);
                    }

                    _ = PumpAsync(near, far);
                    _ = PumpAsync(far, near);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private async Task PumpAsync(System.Net.Sockets.TcpClient from, System.Net.Sockets.TcpClient to)
        {
            try
            {
                await from.GetStream().CopyToAsync(to.GetStream(), _stop.Token);
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
            {
            }
            finally
            {
                from.Close();
                to.Close();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_stop.IsCancellationRequested)
            {
                return;
            }

            await _stop.CancelAsync();
            _listener.Stop();
            lock (_open)
            {
                _open.ForEach(c => c.Close());
            }

            await _accepting;
        }
    }
}
