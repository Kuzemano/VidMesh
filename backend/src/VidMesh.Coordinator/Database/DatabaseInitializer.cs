using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace VidMesh.Coordinator;

/// <summary>Prepares the SQLite file when the Coordinator starts.</summary>
public static class DatabaseInitializer
{
    /// <summary>
    /// Creates the database folder and file if they don't exist, creates the tables, and switches SQLite to WAL mode.
    /// Safe to run on every start: an existing database and its data are left untouched.
    /// If something is wrong (unwritable path, ...) this throws, so the Coordinator fails at startup with a clear
    /// error instead of failing on the first upload.
    /// </summary>
    public static WebApplication InitializeDatabase(this WebApplication app)
    {
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("VidMesh.Database");

        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CoordinatorDb>();

        // SQLite creates the file but NOT its folder.
        var dataSource = new SqliteConnectionStringBuilder(db.Database.GetConnectionString()).DataSource;
        var location = dataSource is "" or ":memory:" ? dataSource : Path.GetFullPath(dataSource);
        if (location is not ("" or ":memory:"))
            Directory.CreateDirectory(Path.GetDirectoryName(location)!);

        // Creates the three tables only if the file is new. It never updates an existing schema:
        // after changing an entity, delete the .db file.
        db.Database.EnsureCreated();

        var journalMode = EnableWal(db);
        if (journalMode.Equals("wal", StringComparison.OrdinalIgnoreCase))
            logger.LogInformation("Database ready at {Path} (journal mode: {Mode})", location, journalMode);
        else
            logger.LogWarning("Database ready at {Path}, but WAL mode was not enabled (journal mode: {Mode}). " +
                              "Readers may block the writer under load", location, journalMode);

        return app;
    }

    /// <summary>
    /// WAL = write-ahead logging: readers don't block the writer and the writer doesn't block readers.
    /// The upload worker, repair loop and HTTP requests all use the database at once, so this matters.
    /// The setting is stored in the database file, so it persists across restarts.
    /// Returns the journal mode SQLite actually ended up with.
    /// </summary>
    private static string EnableWal(CoordinatorDb db)
    {
        db.Database.OpenConnection();
        try
        {
            using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL;";
            return command.ExecuteScalar()?.ToString() ?? "unknown";
        }
        finally
        {
            db.Database.CloseConnection();
        }
    }
}
