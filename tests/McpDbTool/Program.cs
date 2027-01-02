using System.Globalization;
using Microsoft.Data.Sqlite;

// Small verification helper used by tests/run-mcp-tests.ps1 to inspect the lingo-mcp SQLite database.
// Usage: lingo-mcp-dbtool get <dbPath> <sql>   -> prints the first column of the first row
//        lingo-mcp-dbtool exec <dbPath> <sql>  -> executes a statement, prints affected rows

if (args.Length < 3)
{
    Console.Error.WriteLine("usage: lingo-mcp-dbtool <get|exec> <databasePath> <sql>");
    return 2;
}

string mode = args[0].Trim().ToLowerInvariant();
string databasePath = Path.GetFullPath(args[1]);
string sql = args[2];

try
{
    var builder = new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
        Mode = mode == "get" ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
        Pooling = false,
        DefaultTimeout = 5,
    };
    using var connection = new SqliteConnection(builder.ToString());
    connection.Open();
    using SqliteCommand command = connection.CreateCommand();
    command.CommandText = sql;
    if (mode == "get")
    {
        object? value = command.ExecuteScalar();
        if (value is null || value is DBNull)
        {
            Console.Out.Write(string.Empty);
        }
        else if (value is byte[] bytes)
        {
            Console.Out.Write(Convert.ToBase64String(bytes));
        }
        else
        {
            Console.Out.Write(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
        }
    }
    else if (mode == "exec")
    {
        int affected = command.ExecuteNonQuery();
        Console.Out.Write(affected.ToString(CultureInfo.InvariantCulture));
    }
    else
    {
        Console.Error.WriteLine("unknown mode: " + mode);
        return 2;
    }

    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
