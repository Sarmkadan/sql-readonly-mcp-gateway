using Microsoft.Data.Sqlite;

namespace SqlReadonlyMcpGateway.Tests;

public sealed class CellReaderTests : IDisposable
{
    private readonly TestDatabase _db = new();

    public CellReaderTests()
    {
        using (var conn = new SqliteConnection(_db.ConnectionString))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE docs (id INTEGER PRIMARY KEY, body TEXT, payload BLOB, note TEXT);
                INSERT INTO docs VALUES (1, $body, zeroblob(5000), 'short');
                INSERT INTO docs VALUES (2, NULL, NULL, NULL);
                INSERT INTO docs VALUES (3, 'x', zeroblob(32), 'x');
                """;
            cmd.Parameters.AddWithValue("$body", new string('x', 1_000_000));
            cmd.ExecuteNonQuery();
        }

        File.WriteAllText(_db.PolicyPath, $"""
            dialect: sqlite
            connectionString: "{_db.ConnectionString}"
            maxRows: 10
            timeoutSeconds: 5
            schemas:
              - name: main
                tables:
                  - name: users
                    columns: [id, name, email]
                    masked: [email]
                  - name: docs
                    columns: [id, body, payload, note]
            """);
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Long_text_is_read_only_up_to_the_inline_limit()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var result = await service.QueryAsync("SELECT id, body FROM docs WHERE id = 1");
            var value = Assert.IsType<string>(result.Rows[0][1]);
            Assert.True(value.Length <= ResultShaper.MaxCellLength + 1, $"cell held {value.Length} characters");
            Assert.Equal(new string('x', ResultShaper.MaxCellLength + 1), value);
        }
    }

    [Fact]
    public async Task Long_text_cell_ends_with_ellipsis_in_markdown()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var text = await service.RunQueryAsync("SELECT id, body FROM docs WHERE id = 1");
            Assert.Contains("| 1 | " + new string('x', ResultShaper.MaxCellLength) + "... |", text);
        }
    }

    [Fact]
    public async Task Blob_column_renders_as_byte_count()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var text = await service.RunQueryAsync("SELECT id, payload FROM docs WHERE id = 1");
            Assert.Contains("| 1 | <5000 bytes> |", text);
        }
    }

    [Fact]
    public async Task Small_blob_still_renders_as_hex()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var text = await service.RunQueryAsync("SELECT id, payload FROM docs WHERE id = 3");
            Assert.Contains("| 3 | 0x" + new string('0', 64) + " |", text);
        }
    }

    [Fact]
    public async Task Short_text_integer_and_null_cells_are_unchanged()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var text = await service.QueryAsync("SELECT id, note FROM docs WHERE id = 1");
            Assert.Equal(1L, text.Rows[0][0]);
            Assert.Equal("short", text.Rows[0][1]);

            var nulls = await service.QueryAsync("SELECT body FROM docs WHERE id = 2");
            Assert.Null(nulls.Rows[0][0]);
        }
    }

    [Fact]
    public async Task Masked_column_returns_mask_value()
    {
        var (policies, service, audit) = _db.CreateService();
        using (policies)
        using (service)
        using (audit)
        {
            var result = await service.QueryAsync("SELECT id, email FROM users WHERE id = 1");
            Assert.Equal("***", result.Rows[0][1]);
        }
    }
}
