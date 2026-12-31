using Microsoft.EntityFrameworkCore;
using VesperaHub.Server.Models;

namespace VesperaHub.Server.Data;

public class VesperaDbContext(DbContextOptions<VesperaDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<Room> Rooms => Set<Room>();
    public DbSet<VoiceChannel> VoiceChannels => Set<VoiceChannel>();
    public DbSet<Message> Messages => Set<Message>();
    public DbSet<Attachment> Attachments => Set<Attachment>();
    public DbSet<Reaction> Reactions => Set<Reaction>();
    public DbSet<MessageReceipt> MessageReceipts => Set<MessageReceipt>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<User>(e =>
        {
            e.Property(u => u.Username).HasMaxLength(20);
            e.Property(u => u.NormalizedUsername).HasMaxLength(20);
            e.HasIndex(u => u.NormalizedUsername).IsUnique();
            e.Property(u => u.Email).HasMaxLength(254);
            e.Property(u => u.NormalizedEmail).HasMaxLength(254);
            e.HasIndex(u => u.NormalizedEmail).IsUnique();
            e.HasIndex(u => u.GoogleSubject).IsUnique();
        });

        model.Entity<Room>(e =>
        {
            e.Property(r => r.Name).HasMaxLength(32);
            e.Property(r => r.Description).HasMaxLength(200);
            e.HasIndex(r => r.Name).IsUnique();

            var seeded = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            e.HasData(
                new Room { Id = 1, Name = "general", Description = "Talk about anything", CreatedAt = seeded },
                new Room { Id = 2, Name = "dev", Description = "Code, builds and bugs", CreatedAt = seeded },
                new Room { Id = 3, Name = "random", Description = "Off-topic and fun", CreatedAt = seeded },
                new Room { Id = 4, Name = "nsfw", Description = "Adults-only mature content (18+)", IsNsfw = true, CreatedAt = seeded });
        });

        model.Entity<VoiceChannel>(e =>
        {
            e.Property(v => v.Name).HasMaxLength(32);
            e.HasOne(v => v.Room).WithMany().HasForeignKey(v => v.RoomId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(v => new { v.RoomId, v.Name }).IsUnique();
            var seeded = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            e.HasData(
                new VoiceChannel { Id = 1, RoomId = 1, Name = "lobby", CreatedAt = seeded },
                new VoiceChannel { Id = 2, RoomId = 1, Name = "chill", CreatedAt = seeded });
        });

        model.Entity<Message>(e =>
        {
            e.HasOne(m => m.Room).WithMany().HasForeignKey(m => m.RoomId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(m => m.VoiceChannel).WithMany().HasForeignKey(m => m.VoiceChannelId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(m => m.Sender).WithMany().HasForeignKey(m => m.SenderId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(m => m.Recipient).WithMany().HasForeignKey(m => m.RecipientId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(m => m.ReplyTo).WithMany().HasForeignKey(m => m.ReplyToId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(m => m.Attachment).WithMany().HasForeignKey(m => m.AttachmentId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(m => new { m.RoomId, m.Id });
            e.HasIndex(m => new { m.VoiceChannelId, m.Id });
            e.HasIndex(m => new { m.SenderId, m.RecipientId });
            e.HasIndex(m => m.ExpiresAt);
        });

        model.Entity<Attachment>(e =>
        {
            e.Property(a => a.FileName).HasMaxLength(120);
            e.HasOne(a => a.Uploader).WithMany().HasForeignKey(a => a.UploaderId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<Reaction>(e =>
        {
            e.HasKey(r => new { r.MessageId, r.UserId, r.Emoji });
            e.HasOne(r => r.Message).WithMany(m => m.Reactions).HasForeignKey(r => r.MessageId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(r => r.User).WithMany().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<MessageReceipt>(e =>
        {
            e.HasKey(r => new { r.MessageId, r.UserId });
            e.HasOne(r => r.Message).WithMany(m => m.Receipts).HasForeignKey(r => r.MessageId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(r => r.User).WithMany().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
