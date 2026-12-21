using Soenneker.Extensions.ValueTask;
using System;
using Soenneker.Utils.AsyncInitializers;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Soenneker.Cloudflare.OpenApiClient.Models;
using Soenneker.Cloudflare.D1.Abstract;
using Soenneker.Librarian.Core;

namespace Soenneker.Librarian.D1;

public sealed class D1LibrarianDatabase : SnapshotLibrarianDatabase
{
    private readonly ICloudflareD1Util _d1;
    private readonly string _accountId;
    private readonly string _apiKey;
    private readonly string _databaseId;
    private readonly string _name;
    private readonly AsyncInitializer _initializer;

    public D1LibrarianDatabase(IConfiguration configuration, ICloudflareD1Util d1, ILogger<D1LibrarianDatabase> logger)
        : this(Required(configuration, "AccountId"), Required(configuration, "ApiKey"),
            Required(configuration, "DatabaseId"), d1, logger, configuration["Librarian:D1:Name"] ?? "librarian")
    {
    }

    public D1LibrarianDatabase(string accountId, string apiKey, string databaseId, ICloudflareD1Util d1, ILogger logger,
        string name = "librarian") : base(logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseId);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(d1);
        _accountId = accountId;
        _apiKey = apiKey;
        _databaseId = databaseId;
        _name = name;
        _d1 = d1;
        _initializer = new AsyncInitializer(async token =>
        {
            using JsonDocument created = await Query(
                "CREATE TABLE IF NOT EXISTS librarian_snapshots (name TEXT PRIMARY KEY, value TEXT NOT NULL)", [],
                token).NoSync();
        });
    }

    private static string Required(IConfiguration configuration, string key) => configuration[$"Librarian:D1:{key}"] ??
        throw new InvalidOperationException($"Missing configuration: Librarian:D1:{key}");

    protected override async ValueTask<string?> ReadSnapshot(CancellationToken cancellationToken)
    {
        await _initializer.Init(cancellationToken).NoSync();

        using JsonDocument response =
            await Query("SELECT value FROM librarian_snapshots WHERE name = ?", [_name], cancellationToken).NoSync();
        JsonElement rows = response.RootElement.GetProperty("result"u8)[0].GetProperty("results"u8);
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 1)
            throw new InvalidDataException("Invalid D1 snapshot query result.");
        return rows.GetArrayLength() == 0
            ? null
            : rows[0].GetProperty("value"u8).GetString() ??
              throw new InvalidDataException("D1 returned a null snapshot.");
    }

    protected override async ValueTask WriteSnapshot(string json, CancellationToken cancellationToken)
    {
        // D1 limits an individual row to 2 MB. Leave space for the logical database name and row overhead.
        if ((long)Encoding.UTF8.GetByteCount(json) + Encoding.UTF8.GetByteCount(_name) > 1_900_000)
            throw new InvalidOperationException(
                "The D1 Librarian snapshot exceeds the supported 1,900,000-byte size. Use R2 for larger snapshots.");
        using JsonDocument response = await Query(
            "INSERT INTO librarian_snapshots (name, value) VALUES (?, ?) ON CONFLICT(name) DO UPDATE SET value = excluded.value",
            [_name, json], cancellationToken).NoSync();
    }

    public override async ValueTask DisposeAsync()
    {
        // A failed flush must leave initialization available for a later disposal retry.
        await base.DisposeAsync().NoSync();
        await _initializer.DisposeAsync().NoSync();
    }

    private async ValueTask<JsonDocument> Query(string sql, List<string> parameters, CancellationToken token)
    {
        var body = new D1BatchQuery { D1SingleQuery = new D1SingleQuery { Sql = sql, Params = parameters } };
        JsonDocument response = await _d1.QueryDocument(_accountId, _apiKey, _databaseId, body, token).NoSync();
        try
        {
            JsonElement root = response.RootElement;
            if (!root.TryGetProperty("success"u8, out JsonElement success) || success.ValueKind != JsonValueKind.True ||
                (root.TryGetProperty("errors"u8, out JsonElement errors) && errors.ValueKind == JsonValueKind.Array &&
                 errors.GetArrayLength() > 0) || !root.TryGetProperty("result"u8, out JsonElement results) ||
                results.ValueKind != JsonValueKind.Array || results.GetArrayLength() != 1 ||
                !results[0].TryGetProperty("success"u8, out JsonElement statementSuccess) ||
                statementSuccess.ValueKind != JsonValueKind.True)
                throw new InvalidDataException("D1 rejected the Librarian query or returned an invalid result.");
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}