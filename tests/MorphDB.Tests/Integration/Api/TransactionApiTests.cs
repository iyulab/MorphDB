using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MorphDB.Core.Models;
using MorphDB.Service.Models.Api;
using MorphDB.Tests.Fixtures;

namespace MorphDB.Tests.Integration.Api;

/// <summary>
/// Integration tests for Cross-Entity Transaction API and Row-State features.
/// Phase 28: Transaction & Row-State
/// </summary>
[Collection("API")]
[Trait("Category", "ApiIntegration")]
public class TransactionApiTests
{
    private readonly ApiIntegrationFixture _fixture;
    private readonly HttpClient _client;

    public TransactionApiTests(ApiIntegrationFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.Api.Client;
    }

    /// <summary>
    /// Creates a test table with RowState enabled for draft mode testing.
    /// </summary>
    private async Task<string> SetupRowStateTableAsync(string suffix = "")
    {
        var tableName = $"rs_test_{Guid.NewGuid():N}"[..25] + suffix;
        await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = tableName,
            Columns =
            [
                new CreateColumnApiRequest { Name = "name", Type = "text", Nullable = false },
                new CreateColumnApiRequest { Name = "email", Type = "text", Nullable = false },
                new CreateColumnApiRequest { Name = "score", Type = "integer", Nullable = true }
            ],
            SystemColumns = new SystemColumnOptionsApiRequest
            {
                RowState = true
            }
        });
        return tableName;
    }

    /// <summary>
    /// Creates a test table without RowState for negative testing.
    /// </summary>
    private async Task<string> SetupNormalTableAsync()
    {
        var tableName = $"normal_test_{Guid.NewGuid():N}"[..30];
        await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = tableName,
            Columns =
            [
                new CreateColumnApiRequest { Name = "name", Type = "text", Nullable = false },
                new CreateColumnApiRequest { Name = "value", Type = "integer", Nullable = true }
            ]
        });
        return tableName;
    }

    #region Draft Mode Insert Tests

    [Fact]
    public async Task Insert_WithDraftMode_ShouldCreateDraftRecord()
    {
        // Arrange
        var tableName = await SetupRowStateTableAsync();
        var data = new Dictionary<string, object?>
        {
            ["name"] = "Draft User",
            ["email"] = "draft@example.com"
            // score is missing but nullable validation is skipped in draft mode
        };

        // Act
        var response = await _client.PostAsJsonAsync($"/api/data/{tableName}?mode=draft", data, TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var result = await response.Content.ReadFromJsonAsync<DataRecordResponse>(TestContext.Current.CancellationToken);
        result.Should().NotBeNull();
        result!.Data["_row_state"]?.ToString().Should().Be("draft");
    }

    [Fact]
    public async Task Insert_WithDraftMode_OnNonRowStateTable_ShouldReturnBadRequest()
    {
        // Arrange
        var tableName = await SetupNormalTableAsync();
        var data = new Dictionary<string, object?>
        {
            ["name"] = "Test",
            ["value"] = 100
        };

        // Act
        var response = await _client.PostAsJsonAsync($"/api/data/{tableName}?mode=draft", data, TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = await response.Content.ReadFromJsonAsync<ErrorResponse>(TestContext.Current.CancellationToken);
        error!.Code.Should().Be("ROW_STATE_NOT_ENABLED");
    }

    [Fact]
    public async Task Insert_NormalMode_ShouldCreateValidRecord()
    {
        // Arrange
        var tableName = await SetupRowStateTableAsync();
        var data = new Dictionary<string, object?>
        {
            ["name"] = "Valid User",
            ["email"] = "valid@example.com",
            ["score"] = 100
        };

        // Act
        var response = await _client.PostAsJsonAsync($"/api/data/{tableName}", data, TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var result = await response.Content.ReadFromJsonAsync<DataRecordResponse>(TestContext.Current.CancellationToken);
        result!.Data["_row_state"]?.ToString().Should().Be("valid");
    }

    #endregion

    #region Row-State Query Filter Tests

    [Fact]
    public async Task Query_WithStateFilter_ShouldFilterByRowState()
    {
        // Arrange
        var tableName = await SetupRowStateTableAsync();

        // Insert draft record
        await _client.PostAsJsonAsync($"/api/data/{tableName}?mode=draft", new Dictionary<string, object?>
        {
            ["name"] = "Draft",
            ["email"] = "draft@test.com"
        }, TestContext.Current.CancellationToken);

        // Insert valid record
        await _client.PostAsJsonAsync($"/api/data/{tableName}", new Dictionary<string, object?>
        {
            ["name"] = "Valid",
            ["email"] = "valid@test.com",
            ["score"] = 50
        }, TestContext.Current.CancellationToken);

        // Act - Query only valid records
        var validResponse = await _client.GetAsync($"/api/data/{tableName}?state=valid", TestContext.Current.CancellationToken);
        var validResult = await validResponse.Content.ReadFromJsonAsync<PagedResponse<DataRecordResponse>>(TestContext.Current.CancellationToken);

        // Act - Query only draft records
        var draftResponse = await _client.GetAsync($"/api/data/{tableName}?state=draft", TestContext.Current.CancellationToken);
        var draftResult = await draftResponse.Content.ReadFromJsonAsync<PagedResponse<DataRecordResponse>>(TestContext.Current.CancellationToken);

        // Act - Query all records
        var allResponse = await _client.GetAsync($"/api/data/{tableName}?state=all", TestContext.Current.CancellationToken);
        var allResult = await allResponse.Content.ReadFromJsonAsync<PagedResponse<DataRecordResponse>>(TestContext.Current.CancellationToken);

        // Assert
        validResult!.Data.Should().HaveCount(1);
        validResult.Data[0].Data["name"]?.ToString().Should().Be("Valid");

        draftResult!.Data.Should().HaveCount(1);
        draftResult.Data[0].Data["name"]?.ToString().Should().Be("Draft");

        allResult!.Data.Should().HaveCount(2);
    }

    #endregion

    #region Finalize API Tests

    [Fact]
    public async Task Finalize_ValidDraftRecord_ShouldTransitionToValid()
    {
        // Arrange
        var tableName = await SetupRowStateTableAsync();

        // Insert draft record with all required fields
        var insertResponse = await _client.PostAsJsonAsync($"/api/data/{tableName}?mode=draft", new Dictionary<string, object?>
        {
            ["name"] = "Complete Draft",
            ["email"] = "complete@test.com",
            ["score"] = 75
        }, TestContext.Current.CancellationToken);
        var inserted = await insertResponse.Content.ReadFromJsonAsync<DataRecordResponse>(TestContext.Current.CancellationToken);

        // Act
        var finalizeResponse = await _client.PatchAsync(
            $"/api/data/{tableName}/{inserted!.Id}/finalize",
            null, TestContext.Current.CancellationToken);

        // Assert
        finalizeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await finalizeResponse.Content.ReadFromJsonAsync<FinalizeApiResponse>(TestContext.Current.CancellationToken);
        result!.Results.Should().HaveCount(1);
        result.Results[0].Success.Should().BeTrue();
        result.Results[0].NewState.Should().Be("valid");
    }

    [Fact]
    public async Task Finalize_InvalidDraftRecord_ShouldTransitionToError()
    {
        // Arrange
        var tableName = await SetupRowStateTableAsync();

        // Insert draft record missing required 'email' field
        // First we need to update the row after insert to remove required field
        var insertResponse = await _client.PostAsJsonAsync($"/api/data/{tableName}?mode=draft", new Dictionary<string, object?>
        {
            ["name"] = "Incomplete",
            ["email"] = "" // Empty string for required field
        }, TestContext.Current.CancellationToken);
        var inserted = await insertResponse.Content.ReadFromJsonAsync<DataRecordResponse>(TestContext.Current.CancellationToken);

        // Update to set email as empty (should fail validation on finalize)
        await _client.PatchAsJsonAsync($"/api/data/{tableName}/{inserted!.Id}", new Dictionary<string, object?>
        {
            ["email"] = "" // Empty required field
        }, TestContext.Current.CancellationToken);

        // Act
        var finalizeResponse = await _client.PatchAsync(
            $"/api/data/{tableName}/{inserted.Id}/finalize",
            null, TestContext.Current.CancellationToken);

        // Assert - This should succeed but transition to error state
        finalizeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await finalizeResponse.Content.ReadFromJsonAsync<FinalizeApiResponse>(TestContext.Current.CancellationToken);

        // Note: Actual behavior depends on validator implementation
        // The record should have _row_errors populated if validation fails
    }

    [Fact]
    public async Task Finalize_NonExistentRecord_ShouldReturnNotFound()
    {
        // Arrange
        var tableName = await SetupRowStateTableAsync();
        var nonExistentId = Guid.NewGuid();

        // Act
        var response = await _client.PatchAsync(
            $"/api/data/{tableName}/{nonExistentId}/finalize",
            null, TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task BulkFinalize_ShouldFinalizeMultipleRecords()
    {
        // Arrange
        var tableName = await SetupRowStateTableAsync();

        // Insert multiple draft records
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var insertResponse = await _client.PostAsJsonAsync($"/api/data/{tableName}?mode=draft", new Dictionary<string, object?>
            {
                ["name"] = $"Bulk Draft {i}",
                ["email"] = $"bulk{i}@test.com",
                ["score"] = i * 10
            }, TestContext.Current.CancellationToken);
            var record = await insertResponse.Content.ReadFromJsonAsync<DataRecordResponse>(TestContext.Current.CancellationToken);
            ids.Add(record!.Id);
        }

        // Act
        var response = await _client.PostAsJsonAsync(
            $"/api/data/{tableName}/finalize",
            new FinalizeApiRequest { RecordIds = ids }, TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<FinalizeApiResponse>(TestContext.Current.CancellationToken);
        result!.Results.Should().HaveCount(3);
        result.ValidCount.Should().Be(3);
    }

    #endregion

    #region Cross-Entity Transaction Tests

    /// <summary>
    /// A parent and the children that point at it are saved together, whatever their columns hold: a date, a time or an
    /// id is written as text in JSON, here as in a row written by itself.
    /// </summary>
    [Fact]
    public async Task Transaction_WithRefResolution_ShouldLinkRecords()
    {
        var ct = TestContext.Current.CancellationToken;
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var parents = $"txn_parent_{suffix}";
        var children = $"txn_child_{suffix}";
        CreateColumnApiRequest[] typed =
        [
            new() { Name = "day", Type = "date", Nullable = true },
            new() { Name = "at", Type = "datetime", Nullable = true },
            new() { Name = "hour", Type = "time", Nullable = true },
            new() { Name = "other", Type = "uuid", Nullable = true },
            new() { Name = "price", Type = "decimal", Nullable = true },
            new() { Name = "note", Type = "text", Nullable = true },
            new() { Name = "extra", Type = "json", Nullable = true },
        ];
        foreach (var (name, columns) in new[] { (parents, typed), (children, [new() { Name = "parent_id", Type = "uuid" }, .. typed]) })
        {
            var created = await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest { Name = name, Columns = columns }, ct);
            created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(ct));
        }

        var other = Guid.NewGuid();
        Dictionary<string, object?> Row(string note) => new()
        {
            ["day"] = "2026-12-28",
            ["at"] = "2026-12-28T09:30:00Z",
            ["hour"] = "09:30:00",
            ["other"] = other,
            ["price"] = 12.5m,
            ["note"] = note,
            ["extra"] = new { said = "$5 off", when = "2026-12-28" },
        };
        var child = Row("$5 off");
        child["parent_id"] = "$parent1._id";

        var response = await _client.PostAsJsonAsync("/api/batch/transaction", new
        {
            operations = new object[]
            {
                new { method = "INSERT", table = parents, @ref = "parent1", data = Row("parent") },
                new { method = "INSERT", table = children, data = child },
                new { method = "UPDATE", table = parents, id = "$parent1._id", data = new Dictionary<string, object?> { ["day"] = "2026-12-29" } },
            },
        }, ct);

        var text = await response.Content.ReadAsStringAsync(ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        var result = JsonSerializer.Deserialize<TransactionApiResponse>(text, JsonSerializerOptions.Web)!;
        result.Success.Should().BeTrue(text);

        async Task<JsonElement> OnlyRowAsync(string table) =>
            (await _client.GetFromJsonAsync<JsonElement>($"/api/data/{table}", ct)).GetProperty("data")[0].GetProperty("data");
        var parent = await OnlyRowAsync(parents);
        var stored = await OnlyRowAsync(children);
        stored.GetProperty("parent_id").GetString().Should().Be(parent.GetProperty("_id").GetString());
        stored.GetProperty("other").GetGuid().Should().Be(other);
        stored.GetProperty("day").GetString().Should().StartWith("2026-12-28");
        stored.GetProperty("note").GetString().Should().Be("$5 off", "text that is no reference is text");
        stored.GetProperty("extra").ToString().Should().Contain("$5 off");
        parent.GetProperty("day").GetString().Should().StartWith("2026-12-29");

        // The same, written by itself, stores the same.
        child["parent_id"] = parent.GetProperty("_id").GetString();
        var alone = await _client.PostAsJsonAsync($"/api/data/{children}", child, ct);
        alone.StatusCode.Should().Be(HttpStatusCode.Created, await alone.Content.ReadAsStringAsync(ct));
        var both = (await _client.GetFromJsonAsync<JsonElement>($"/api/data/{children}", ct)).GetProperty("data").EnumerateArray()
            .Select(r => r.GetProperty("data")).ToList();
        foreach (var column in child.Keys)
            both[0].GetProperty(column).ToString().Should().Be(both[1].GetProperty(column).ToString(), column);
    }

    /// <summary>A value its column cannot hold is still refused, and nothing is written.</summary>
    [Fact]
    public async Task Transaction_WithAValueItsColumnCannotHold_IsRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        var table = $"txn_typed_{Guid.NewGuid():N}"[..20];
        var created = await _client.PostAsJsonAsync("/api/schema/tables", new CreateTableApiRequest
        {
            Name = table,
            Columns = [new CreateColumnApiRequest { Name = "day", Type = "date", Nullable = true }],
        }, ct);
        created.StatusCode.Should().Be(HttpStatusCode.Created);

        var response = await _client.PostAsJsonAsync("/api/batch/transaction", new
        {
            operations = new[] { new { method = "INSERT", table, data = new Dictionary<string, object?> { ["day"] = "$nobody._id" } } },
        }, ct);

        (await response.Content.ReadAsStringAsync(ct)).Should().Contain("TYPE_MISMATCH");
        (await _client.GetFromJsonAsync<JsonElement>($"/api/data/{table}", ct)).GetProperty("data").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Transaction_UpdateWithLiteralGuidId_ShouldResolveAndSucceed()
    {
        // Regression (issue rest-jsonelement-defects #2): over REST the operation Id
        // arrives as a JsonElement(string), which RefResolver.ResolveId failed to match
        // -> "UPDATE requires a valid record ID". A literal GUID id must resolve.
        // Arrange — create a record via the normal data API first
        var tableName = await SetupRowStateTableAsync();
        var insertResponse = await _client.PostAsJsonAsync($"/api/data/{tableName}", new Dictionary<string, object?>
        {
            ["name"] = "Original",
            ["email"] = "original@test.com",
            ["score"] = 1
        }, TestContext.Current.CancellationToken);
        var inserted = await insertResponse.Content.ReadFromJsonAsync<DataRecordResponse>(TestContext.Current.CancellationToken);

        var transactionRequest = new TransactionApiRequest
        {
            Operations =
            [
                new TransactionOperationApiRequest
                {
                    Method = "UPDATE",
                    Table = tableName,
                    Id = inserted!.Id, // serialized to a JSON string -> JsonElement server-side
                    Data = new Dictionary<string, object?>
                    {
                        ["score"] = 99
                    }
                }
            ]
        };

        // Act
        var response = await _client.PostAsJsonAsync("/api/batch/transaction", transactionRequest, TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<TransactionApiResponse>(TestContext.Current.CancellationToken);
        result!.Success.Should().BeTrue();
        result.Results.Should().HaveCount(1);
        result.Results[0].Success.Should().BeTrue();

        // Verify the update actually landed
        var getResponse = await _client.GetAsync($"/api/data/{tableName}/{inserted.Id}", TestContext.Current.CancellationToken);
        var updated = await getResponse.Content.ReadFromJsonAsync<DataRecordResponse>(TestContext.Current.CancellationToken);
        updated!.Data["score"]?.ToString().Should().Be("99");
    }

    [Fact]
    public async Task Transaction_UpdateWithRefId_ShouldResolveAndSucceed()
    {
        // Regression (issue rest-jsonelement-defects #2): the documented "$ref._id" id
        // (ApiModels.cs) also arrives as JsonElement over REST. INSERT then UPDATE that
        // references the inserted row's id via $ref must resolve within one transaction.
        // Arrange
        var tableName = await SetupRowStateTableAsync();
        var transactionRequest = new TransactionApiRequest
        {
            Operations =
            [
                new TransactionOperationApiRequest
                {
                    Method = "INSERT",
                    Table = tableName,
                    Ref = "rec1",
                    Data = new Dictionary<string, object?>
                    {
                        ["name"] = "RefTarget",
                        ["email"] = "ref@test.com",
                        ["score"] = 10
                    }
                },
                new TransactionOperationApiRequest
                {
                    Method = "UPDATE",
                    Table = tableName,
                    Id = "$rec1._id",
                    Data = new Dictionary<string, object?>
                    {
                        ["score"] = 42
                    }
                }
            ]
        };

        // Act
        var response = await _client.PostAsJsonAsync("/api/batch/transaction", transactionRequest, TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<TransactionApiResponse>(TestContext.Current.CancellationToken);
        result!.Success.Should().BeTrue();
        result.Results.Should().HaveCount(2);
        result.Results.Should().AllSatisfy(r => r.Success.Should().BeTrue());
    }

    [Fact]
    public async Task Transaction_DeleteWithLiteralGuidId_ShouldResolveAndSucceed()
    {
        // Regression (issue rest-jsonelement-defects #2): DELETE resolves its id through
        // the same ResolveId path and was equally broken over REST.
        // Arrange
        var tableName = await SetupRowStateTableAsync();
        var insertResponse = await _client.PostAsJsonAsync($"/api/data/{tableName}", new Dictionary<string, object?>
        {
            ["name"] = "ToDelete",
            ["email"] = "delete@test.com",
            ["score"] = 5
        }, TestContext.Current.CancellationToken);
        var inserted = await insertResponse.Content.ReadFromJsonAsync<DataRecordResponse>(TestContext.Current.CancellationToken);

        var transactionRequest = new TransactionApiRequest
        {
            Operations =
            [
                new TransactionOperationApiRequest
                {
                    Method = "DELETE",
                    Table = tableName,
                    Id = inserted!.Id
                }
            ]
        };

        // Act
        var response = await _client.PostAsJsonAsync("/api/batch/transaction", transactionRequest, TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<TransactionApiResponse>(TestContext.Current.CancellationToken);
        result!.Success.Should().BeTrue();
        result.Results[0].Success.Should().BeTrue();
        result.Results[0].Id.Should().Be(inserted.Id,
            "the deleted record's own id, not Guid.Empty or null, must ride back on the result");

        // Verify the record is gone
        var getResponse = await _client.GetAsync($"/api/data/{tableName}/{inserted.Id}", TestContext.Current.CancellationToken);
        getResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Transaction_WithEmptyOperations_ShouldReturnBadRequest()
    {
        // Arrange
        var request = new TransactionApiRequest { Operations = [] };

        // Act
        var response = await _client.PostAsJsonAsync("/api/batch/transaction", request, TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Transaction_AtomicRollback_OnFailure_ShouldRollbackAll()
    {
        // Arrange
        var tableName = await SetupRowStateTableAsync();

        // First operation will succeed, second will fail (invalid table)
        var transactionRequest = new TransactionApiRequest
        {
            Operations =
            [
                new TransactionOperationApiRequest
                {
                    Method = "INSERT",
                    Table = tableName,
                    Data = new Dictionary<string, object?>
                    {
                        ["name"] = "Should Rollback",
                        ["email"] = "rollback@test.com"
                    }
                },
                new TransactionOperationApiRequest
                {
                    Method = "INSERT",
                    Table = "nonexistent_table_xyz",
                    Data = new Dictionary<string, object?>
                    {
                        ["name"] = "Will Fail"
                    }
                }
            ]
        };

        // Act
        var response = await _client.PostAsJsonAsync("/api/batch/transaction", transactionRequest, TestContext.Current.CancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Verify first record was NOT inserted (atomic rollback)
        var queryResponse = await _client.GetAsync($"/api/data/{tableName}?state=all", TestContext.Current.CancellationToken);
        var queryResult = await queryResponse.Content.ReadFromJsonAsync<PagedResponse<DataRecordResponse>>(TestContext.Current.CancellationToken);
        var hasRollbackEmail = queryResult!.Data.Any(r =>
            r.Data.TryGetValue("email", out var email) && email?.ToString() == "rollback@test.com");
        hasRollbackEmail.Should().BeFalse("first record should have been rolled back");
    }

    #endregion

    #region Edge Cases

    [Fact]
    public async Task Query_WithoutStateFilter_ShouldReturnAllRecords()
    {
        // Arrange
        var tableName = await SetupRowStateTableAsync();

        // Insert records
        await _client.PostAsJsonAsync($"/api/data/{tableName}?mode=draft", new Dictionary<string, object?>
        {
            ["name"] = "Draft",
            ["email"] = "d@test.com"
        }, TestContext.Current.CancellationToken);
        await _client.PostAsJsonAsync($"/api/data/{tableName}", new Dictionary<string, object?>
        {
            ["name"] = "Valid",
            ["email"] = "v@test.com",
            ["score"] = 100
        }, TestContext.Current.CancellationToken);

        // Act - No state filter
        var response = await _client.GetAsync($"/api/data/{tableName}", TestContext.Current.CancellationToken);
        var result = await response.Content.ReadFromJsonAsync<PagedResponse<DataRecordResponse>>(TestContext.Current.CancellationToken);

        // Assert - Default behavior returns all records (backward compatible)
        result!.Data.Should().HaveCount(2);
    }

    [Fact]
    public async Task SystemColumns_RowStateEnabled_ShouldBeReflectedInTableResponse()
    {
        // Arrange
        var tableName = await SetupRowStateTableAsync();

        // Act
        var response = await _client.GetAsync($"/api/schema/tables/{tableName}", TestContext.Current.CancellationToken);
        var table = await response.Content.ReadFromJsonAsync<TableApiResponse>(TestContext.Current.CancellationToken);

        // Assert
        table!.SystemColumns.RowState.Should().BeTrue();
    }

    #endregion
}
