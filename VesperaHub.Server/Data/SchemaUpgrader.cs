using Microsoft.EntityFrameworkCore;

namespace VesperaHub.Server.Data;

/// <summary>
/// Creates the database if it doesn't exist, and upgrades databases created by earlier versions
/// of Vespera Hub in place (adding tables and columns) so existing accounts and messages are kept.
/// Every statement is idempotent, so this is safe to run on every startup.
/// </summary>
public static class SchemaUpgrader
{
    public static void Upgrade(VesperaDbContext db, ILogger logger)
    {
        if (db.Database.EnsureCreated())
        {
            logger.LogInformation("Created a new database.");
            return;
        }

        var userColumns = db.Database
            .SqlQueryRaw<string>("""SELECT "name" AS "Value" FROM pragma_table_info('Users')""")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var newUserColumns = new (string Name, string Sql)[]
        {
            ("Email", """ALTER TABLE "Users" ADD COLUMN "Email" TEXT NULL"""),
            ("NormalizedEmail", """ALTER TABLE "Users" ADD COLUMN "NormalizedEmail" TEXT NULL"""),
            ("EmailVerified", """ALTER TABLE "Users" ADD COLUMN "EmailVerified" INTEGER NOT NULL DEFAULT 1"""),
            ("EmailVerificationTokenHash", """ALTER TABLE "Users" ADD COLUMN "EmailVerificationTokenHash" TEXT NULL"""),
            ("EmailVerificationExpiresAt", """ALTER TABLE "Users" ADD COLUMN "EmailVerificationExpiresAt" TEXT NULL"""),
            ("PasswordResetTokenHash", """ALTER TABLE "Users" ADD COLUMN "PasswordResetTokenHash" TEXT NULL"""),
            ("PasswordResetExpiresAt", """ALTER TABLE "Users" ADD COLUMN "PasswordResetExpiresAt" TEXT NULL"""),
            ("GoogleSubject", """ALTER TABLE "Users" ADD COLUMN "GoogleSubject" TEXT NULL"""),
            ("GooglePictureUrl", """ALTER TABLE "Users" ADD COLUMN "GooglePictureUrl" TEXT NULL"""),
            ("ProfilePictureId", """ALTER TABLE "Users" ADD COLUMN "ProfilePictureId" TEXT NULL"""),
            ("DateOfBirth", """ALTER TABLE "Users" ADD COLUMN "DateOfBirth" TEXT NULL"""),
        };

        foreach (var (name, sql) in newUserColumns)
        {
            if (userColumns.Contains(name)) continue;
            db.Database.ExecuteSqlRaw(sql);
            logger.LogInformation("Database upgrade: added Users.{Column}.", name);
        }

        // Existing accounts predate the age requirement. Mark the migration date as adult
        // only to avoid locking established accounts out; new registrations must provide a DOB.
        db.Database.ExecuteSqlRaw("""
            UPDATE "Users"
            SET "DateOfBirth" = '2000-01-01 00:00:00'
            WHERE "DateOfBirth" IS NULL;
            """);

        db.Database.ExecuteSqlRaw("""CREATE UNIQUE INDEX IF NOT EXISTS "IX_Users_NormalizedEmail" ON "Users" ("NormalizedEmail")""");
        db.Database.ExecuteSqlRaw("""CREATE UNIQUE INDEX IF NOT EXISTS "IX_Users_GoogleSubject" ON "Users" ("GoogleSubject")""");

        var roomColumns = db.Database
            .SqlQueryRaw<string>("""SELECT "name" AS "Value" FROM pragma_table_info('Rooms')""")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!roomColumns.Contains("IsNsfw"))
        {
            db.Database.ExecuteSqlRaw("""ALTER TABLE "Rooms" ADD COLUMN "IsNsfw" INTEGER NOT NULL DEFAULT 0""");
            logger.LogInformation("Database upgrade: added Rooms.IsNsfw.");
        }
        db.Database.ExecuteSqlRaw("""
            INSERT OR IGNORE INTO "Rooms" ("Id", "Name", "Description", "IsNsfw", "CreatedAt")
            VALUES (4, 'nsfw', 'Adults-only mature content (18+)', 1, '2026-01-01 00:00:00');
            """);
        db.Database.ExecuteSqlRaw("""
            UPDATE "Rooms"
            SET "IsNsfw" = 1, "Description" = 'Adults-only mature content (18+)'
            WHERE LOWER("Name") = 'nsfw';
            """);

        db.Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS "Attachments" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_Attachments" PRIMARY KEY,
                "FileName" TEXT NOT NULL,
                "ContentType" TEXT NOT NULL,
                "Size" INTEGER NOT NULL,
                "StoredName" TEXT NOT NULL,
                "UploaderId" INTEGER NOT NULL,
                "CreatedAt" TEXT NOT NULL,
                CONSTRAINT "FK_Attachments_Users_UploaderId" FOREIGN KEY ("UploaderId") REFERENCES "Users" ("Id") ON DELETE RESTRICT
            );
            """);

        db.Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS "Reactions" (
                "MessageId" INTEGER NOT NULL,
                "UserId" INTEGER NOT NULL,
                "Emoji" TEXT NOT NULL,
                CONSTRAINT "PK_Reactions" PRIMARY KEY ("MessageId", "UserId", "Emoji"),
                CONSTRAINT "FK_Reactions_Messages_MessageId" FOREIGN KEY ("MessageId") REFERENCES "Messages" ("Id") ON DELETE CASCADE,
                CONSTRAINT "FK_Reactions_Users_UserId" FOREIGN KEY ("UserId") REFERENCES "Users" ("Id") ON DELETE CASCADE
            );
            """);

        db.Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS "MessageReceipts" (
                "MessageId" INTEGER NOT NULL,
                "UserId" INTEGER NOT NULL,
                "DeliveredAt" TEXT NULL,
                "ReadAt" TEXT NULL,
                CONSTRAINT "PK_MessageReceipts" PRIMARY KEY ("MessageId", "UserId"),
                CONSTRAINT "FK_MessageReceipts_Messages_MessageId" FOREIGN KEY ("MessageId") REFERENCES "Messages" ("Id") ON DELETE CASCADE,
                CONSTRAINT "FK_MessageReceipts_Users_UserId" FOREIGN KEY ("UserId") REFERENCES "Users" ("Id") ON DELETE CASCADE
            );
            """);

        db.Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS "VoiceChannels" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_VoiceChannels" PRIMARY KEY AUTOINCREMENT,
                "RoomId" INTEGER NOT NULL,
                "Name" TEXT NOT NULL,
                "CreatedAt" TEXT NOT NULL,
                CONSTRAINT "FK_VoiceChannels_Rooms_RoomId" FOREIGN KEY ("RoomId") REFERENCES "Rooms" ("Id") ON DELETE CASCADE
            );
            """);
        db.Database.ExecuteSqlRaw("""CREATE UNIQUE INDEX IF NOT EXISTS "IX_VoiceChannels_RoomId_Name" ON "VoiceChannels" ("RoomId", "Name")""");
        db.Database.ExecuteSqlRaw("""
            INSERT OR IGNORE INTO "VoiceChannels" ("Id", "RoomId", "Name", "CreatedAt")
            SELECT 1, "Id", 'lobby', '2026-01-01 00:00:00' FROM "Rooms" WHERE "Name" = 'general';
            """);
        db.Database.ExecuteSqlRaw("""
            INSERT OR IGNORE INTO "VoiceChannels" ("Id", "RoomId", "Name", "CreatedAt")
            SELECT 2, "Id", 'chill', '2026-01-01 00:00:00' FROM "Rooms" WHERE "Name" = 'general';
            """);

        var columns = db.Database
            .SqlQueryRaw<string>("""SELECT "name" AS "Value" FROM pragma_table_info('Messages')""")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var newColumns = new (string Name, string Sql)[]
        {
            ("VoiceChannelId", """ALTER TABLE "Messages" ADD COLUMN "VoiceChannelId" INTEGER NULL REFERENCES "VoiceChannels" ("Id")"""),
            ("EditedAt", """ALTER TABLE "Messages" ADD COLUMN "EditedAt" TEXT NULL"""),
            ("DeletedAt", """ALTER TABLE "Messages" ADD COLUMN "DeletedAt" TEXT NULL"""),
            ("Pinned", """ALTER TABLE "Messages" ADD COLUMN "Pinned" INTEGER NOT NULL DEFAULT 0"""),
            ("PinnedAt", """ALTER TABLE "Messages" ADD COLUMN "PinnedAt" TEXT NULL"""),
            ("ReplyToId", """ALTER TABLE "Messages" ADD COLUMN "ReplyToId" INTEGER NULL REFERENCES "Messages" ("Id")"""),
            ("AttachmentId", """ALTER TABLE "Messages" ADD COLUMN "AttachmentId" TEXT NULL REFERENCES "Attachments" ("Id")"""),
            ("ExpiresAt", """ALTER TABLE "Messages" ADD COLUMN "ExpiresAt" TEXT NULL"""),
        };

        foreach (var (name, sql) in newColumns)
        {
            if (columns.Contains(name)) continue;
            db.Database.ExecuteSqlRaw(sql);
            logger.LogInformation("Database upgrade: added Messages.{Column}.", name);
        }

        db.Database.ExecuteSqlRaw("""CREATE INDEX IF NOT EXISTS "IX_Messages_ReplyToId" ON "Messages" ("ReplyToId")""");
        db.Database.ExecuteSqlRaw("""CREATE INDEX IF NOT EXISTS "IX_Messages_AttachmentId" ON "Messages" ("AttachmentId")""");
        db.Database.ExecuteSqlRaw("""CREATE INDEX IF NOT EXISTS "IX_Messages_ExpiresAt" ON "Messages" ("ExpiresAt")""");
        db.Database.ExecuteSqlRaw("""CREATE INDEX IF NOT EXISTS "IX_Messages_VoiceChannelId_Id" ON "Messages" ("VoiceChannelId", "Id")""");
        db.Database.ExecuteSqlRaw("""CREATE INDEX IF NOT EXISTS "IX_Reactions_UserId" ON "Reactions" ("UserId")""");
        db.Database.ExecuteSqlRaw("""CREATE INDEX IF NOT EXISTS "IX_Attachments_UploaderId" ON "Attachments" ("UploaderId")""");
        db.Database.ExecuteSqlRaw("""CREATE INDEX IF NOT EXISTS "IX_MessageReceipts_UserId" ON "MessageReceipts" ("UserId")""");
    }
}
