using System.Text.Json;
using Microsoft.Data.Sqlite;
using MSHCMedLIS.App.Services;

internal static class SqliteSmokeCommands
{
    public static int Run(string mode)
    {
        try
        {
            using var connection = new SqliteConnection(AppConfig.ConnectionString);
            connection.Open();
            if (mode == "--hold-write-lock")
            {
                using var transaction = connection.BeginTransaction(deferred: false);
                Console.WriteLine("READY");
                Console.Out.Flush();
                Console.In.ReadLine();
                transaction.Rollback();
                return 0;
            }
            using var request = JsonDocument.Parse(Console.In.ReadLine() ?? "");
            using var command = connection.CreateCommand();
            command.CommandText = request.RootElement.GetProperty("Sql").GetString()!;
            if (request.RootElement.TryGetProperty("Parameters", out var parameters))
                foreach (var parameter in parameters.EnumerateObject())
                {
                    object value = parameter.Value.ValueKind switch
                    {
                        JsonValueKind.Null => DBNull.Value,
                        JsonValueKind.String => parameter.Value.GetString()!,
                        JsonValueKind.True => 1L,
                        JsonValueKind.False => 0L,
                        JsonValueKind.Number when parameter.Value.TryGetInt64(out var integer) => integer,
                        JsonValueKind.Number => parameter.Value.GetDouble(),
                        _ => throw new ArgumentException("SQL parameters must be primitive JSON values.")
                    };
                    command.Parameters.AddWithValue(parameter.Name, value);
                }
            object? scalar = null;
            using var reader = command.ExecuteReader();
            do
            {
                if (reader.Read()) scalar = reader.IsDBNull(0) ? null : reader.GetValue(0);
            }
            while (reader.NextResult());
            Console.WriteLine(JsonSerializer.Serialize(scalar));
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetBaseException().Message);
            return 1;
        }
    }
}
