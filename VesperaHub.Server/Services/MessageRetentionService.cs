using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using VesperaHub.Server.Data;
using VesperaHub.Server.Options;

namespace VesperaHub.Server.Services;

public sealed class MessageRetentionService(
    IServiceScopeFactory scopeFactory,
    EncryptionService crypto,
    IWebHostEnvironment environment,
    IOptions<MessageRetentionOptions> retentionOptions,
    ILogger<MessageRetentionService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ExpireMessages(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Message retention cleanup failed.");
            }

            try
            {
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task ExpireMessages(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<VesperaDbContext>();
        DateTime now = DateTime.UtcNow;
        DateTime expirationCutoff = now.AddDays(-retentionOptions.Value.Days);
        var expired = await db.Messages
            .Where(m => m.DeletedAt == null && m.ExpiresAt <= now)
            .OrderBy(m => m.ExpiresAt)
            .Take(500)
            .ToListAsync(cancellationToken);
        if (expired.Count == 0)
            return;

        long[] messageIds = expired.Select(m => m.Id).ToArray();
        Guid[] attachmentIds = expired.Where(m => m.AttachmentId != null)
            .Select(m => m.AttachmentId!.Value)
            .Distinct()
            .ToArray();
        foreach (var message in expired)
        {
            message.DeletedAt = now;
            message.EncryptedContent = crypto.Encrypt("");
            message.AttachmentId = null;
            message.Pinned = false;
            message.PinnedAt = null;
        }

        await db.Reactions.Where(r => messageIds.Contains(r.MessageId)).ExecuteDeleteAsync(cancellationToken);
        await db.MessageReceipts.Where(r => messageIds.Contains(r.MessageId)).ExecuteDeleteAsync(cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        if (attachmentIds.Length == 0)
            return;

        var unused = await db.Attachments
            .Where(a => attachmentIds.Contains(a.Id) && !db.Messages.Any(m => m.AttachmentId == a.Id))
            .ToListAsync(cancellationToken);
        if (unused.Count == 0)
            return;

        db.Attachments.RemoveRange(unused);
        await db.SaveChangesAsync(cancellationToken);

        string folder = Path.Combine(environment.ContentRootPath, "App_Data", "uploads");
        foreach (var attachment in unused)
        {
            string path = Path.Combine(folder, Path.GetFileName(attachment.StoredName));
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (IOException ex)
            {
                logger.LogError(ex, "Could not remove expired attachment file {StoredName}.", attachment.StoredName);
            }
            catch (UnauthorizedAccessException ex)
            {
                logger.LogError(ex, "Could not remove expired attachment file {StoredName}.", attachment.StoredName);
            }
        }
    }
}
