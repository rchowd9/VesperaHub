using Microsoft.EntityFrameworkCore;

namespace VesperaHub.Server.Data;

/// <summary>
/// Creates the PostgreSQL database schema on first startup.
/// </summary>
public static class SchemaUpgrader
{
    public static void Upgrade(VesperaDbContext db, ILogger logger)
    {
        if (db.Database.EnsureCreated())
            logger.LogInformation("Created a new PostgreSQL database.");
        else
            logger.LogInformation("PostgreSQL database schema is available.");
    }
}
