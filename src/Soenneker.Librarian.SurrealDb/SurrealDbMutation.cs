using System;
using Soenneker.Utils.PooledStringBuilders;

namespace Soenneker.Librarian.SurrealDb;

internal readonly record struct SurrealDbMutation(string Table, string IdParameter, string? Prefix, string Mode, string? Expected)
{
    // Every write touches the same logical-database record so snapshot conflicts protect absent-key conditions.
    private const string Begin = "BEGIN TRANSACTION; UPSERT type::record('librarian_guards', $librarian_guard) SET revision=$librarian_nonce; ";
    private const string Commit = " COMMIT TRANSACTION; RETURN true;";

    internal static string ClearTable(string table) => Begin + "DELETE " + table + ";" + Commit;

    internal static string Script(ReadOnlySpan<SurrealDbMutation> mutations)
    {
        if (mutations.Length == 1 && mutations[0] is { Prefix: null, Expected: null, Mode: "delete" or "" })
            return $"{Begin}DELETE type::record('{mutations[0].Table}', ${mutations[0].IdParameter}); {Commit}";

        // Short transactions stay on the stack. Bound the initial rent for very large batches.
        Span<char> initial = stackalloc char[512];
        var sql = mutations.Length <= 2
            ? new PooledStringBuilder(initial)
            : new PooledStringBuilder(Math.Min(mutations.Length, 256) * 256);
        try
        {
            sql.Append(Begin);
            foreach (ref readonly SurrealDbMutation mutation in mutations)
                mutation.AppendTo(ref sql);
            sql.Append(Commit);
            return sql.ToString();
        }
        finally
        {
            sql.Dispose();
        }
    }

    private void AppendRecord(ref PooledStringBuilder sql)
    {
        sql.Append("type::record('");
        sql.Append(Table);
        sql.Append("', $");
        sql.Append(IdParameter);
        sql.Append(')');
    }

    private void AppendTo(ref PooledStringBuilder sql)
    {
        if (Expected is not null || Mode is "add" or "update")
        {
            sql.Append("IF !((SELECT VALUE revision FROM ");
            AppendRecord(ref sql);
            if (Expected is not null)
            {
                sql.Append(") = [$");
                sql.Append(Expected);
                sql.Append(']');
            }
            else
                sql.Append(Mode == "add" ? ") = []" : ") != []");
            sql.Append(") { THROW '" + SurrealDbLibrarianDatabase.FailedCondition + "'; }; ");
        }

        if (Prefix is null)
        {
            sql.Append("DELETE ");
            AppendRecord(ref sql);
            sql.Append(';', ' ');
            return;
        }

        sql.Append("UPSERT ");
        AppendRecord(ref sql);
        sql.Append(" CONTENT {document: $");
        sql.Append(Prefix);
        sql.Append("document, original: $");
        sql.Append(Prefix);
        sql.Append("original, sort: $");
        sql.Append(Prefix);
        sql.Append("sort, revision: $");
        sql.Append(Prefix);
        sql.Append("revision, keys: $");
        sql.Append(Prefix);
        sql.Append("keys}; ");
    }
}
