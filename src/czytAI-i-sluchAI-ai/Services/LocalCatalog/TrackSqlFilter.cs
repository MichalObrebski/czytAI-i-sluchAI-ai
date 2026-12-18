using Microsoft.Data.Sqlite;

namespace czytAI_i_sluchAI_ai.Services.LocalCatalog;

/// <summary>
/// WHERE clause built from conditions on the <c>tracks t</c> table, with every value
/// bound as a parameter (never spliced into the SQL text).
/// </summary>
internal sealed class TrackSqlFilter
{
    private readonly List<string> _conditions = [];
    private readonly Dictionary<string, object> _parameters = [];

    /// <summary>The WHERE clause, or an empty string when there are no conditions.</summary>
    public string Where => _conditions.Count == 0
        ? string.Empty
        : "WHERE " + string.Join("\n  AND ", _conditions.Select(c => $"({c})"));

    /// <summary>Registers a value and returns the parameter name to put in the SQL.</summary>
    public string Bind(object value)
    {
        string name = $"$p{_parameters.Count}";
        _parameters.Add(name, value);
        return name;
    }

    /// <summary>Registers values and returns their parameter names for an <c>IN (...)</c> list.</summary>
    public string BindAll(IEnumerable<string> values) => string.Join(", ", values.Select(v => Bind(v)));

    public void Add(string condition) => _conditions.Add(condition);

    /// <summary>
    /// Adds the condition only if at least <paramref name="minimum"/> tracks still match
    /// with it, so a narrow filter never leaves too few tracks to choose from.
    /// </summary>
    public bool AddIfAtLeast(SqliteConnection connection, string condition, int minimum)
    {
        _conditions.Add(condition);

        using var command = CreateCommand(connection, $"SELECT COUNT(*) FROM tracks t {Where}");
        if (Convert.ToInt32(command.ExecuteScalar()) < minimum)
        {
            _conditions.RemoveAt(_conditions.Count - 1);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Creates a command with every registered parameter; SQLite ignores the ones the
    /// statement does not use.
    /// </summary>
    public SqliteCommand CreateCommand(SqliteConnection connection, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in _parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return command;
    }
}
