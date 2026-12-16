using Dapper;
using Microsoft.Data.Sqlite;

namespace MySync.Data.Operations;

public record AddPath(string Path) : DbOperation
{
	public override void Execute(SqliteConnection connection)
	{
		connection.Execute("INSERT INTO Paths(path) VALUES(@Path);", new {Path = Path});
	}
}