using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using VesperaHub.Server.Data;
using VesperaHub.Server.Models;
using VesperaHub.Server.Options;
using VesperaHub.Server.Services;

namespace VesperaHub.Server.Hubs;

/// <summary>
/// Real-time chat hub.
///
/// Conversations are addressed as "room:&lt;name&gt;", "voice:&lt;room&gt;:&lt;channel&gt;" or "dm:&lt;username&gt;".
///
/// Client → server: JoinRoom, GetHistory, SendMessage, EditMessage, DeleteMessage, ToggleReaction,
///                  Search, GetConversations, Typing, TogglePin, GetPinnedMessages.
/// Server → client: MessageReceived, MessageUpdated, PresenceChanged, OnlineUsersChanged,
///                  UserTyping, RoomCreated.
///
/// Every connection is subscribed to every room's group, so clients get unread counts for all rooms.
/// "Viewing" a room (JoinRoom) only affects presence and typing indicators.
/// </summary>
[Authorize]
public class ChatHub(
    VesperaDbContext db,
    EncryptionService crypto,
    MessageMapper mapper,
    PresenceTracker presence,
    VoicePresenceTracker voicePresence,
    ChatRateLimiter rateLimiter,
    SmartReplyService smartReplies,
    IOptions<MessageRetentionOptions> retentionOptions) : Hub
{
    public const int MaxMessageLength = 4000;
    private const int PageSize = 50;
    private const int SearchScanLimit = 5000;
    private const int SearchResultLimit = 30;

    public static string RoomGroup(string room) => $"room:{room}";
    public static string VoiceGroup(string room, string channel) => $"voice:{room}:{channel}";

    private string Username => Context.User!.Identity!.Name!;
    private int UserId => int.Parse(Context.User!.FindFirst(TokenService.UserIdClaim)!.Value);

    // ---------- Connection lifecycle ----------

    public override async Task OnConnectedAsync()
    {
        presence.Connect(Context.ConnectionId, Username);
        bool adult = await IsAdult();
        var roomQuery = db.Rooms.AsNoTracking();
        foreach (string room in await roomQuery.Where(r => adult || !r.IsNsfw).Select(r => r.Name).ToListAsync())
            await Groups.AddToGroupAsync(Context.ConnectionId, RoomGroup(room));

        await Clients.All.SendAsync("OnlineUsersChanged", presence.OnlineUsers());
        await Clients.All.SendAsync("PresenceStatusChanged", ToPresence(presence.Snapshot(Username)));
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        string? room = presence.Disconnect(Context.ConnectionId);
        if (room is not null)
            await BroadcastPresence(room);
        string? voiceChannel = voicePresence.Leave(Context.ConnectionId);
        if (voiceChannel is not null)
            await BroadcastVoicePresence(voiceChannel);
        await Clients.All.SendAsync("OnlineUsersChanged", presence.OnlineUsers());
        await Clients.All.SendAsync("PresenceStatusChanged", ToPresence(presence.Snapshot(Username)));
        await base.OnDisconnectedAsync(exception);
    }

    /// <summary>Sets this connection's presence status and broadcasts it to all clients.</summary>
    public async Task SetPresenceStatus(string status)
    {
        if (!PresenceTracker.AllowedStatuses.Contains(status))
            throw new HubException("Unknown presence status.");

        string canonical = PresenceTracker.AllowedStatuses
            .OfType<string>()
            .First(value => value.Equals(status, StringComparison.OrdinalIgnoreCase));
        if (presence.SetStatus(Context.ConnectionId, canonical))
            await Clients.All.SendAsync("PresenceStatusChanged", ToPresence(presence.Snapshot(Username)));
    }

    public async Task SetTimeZone(string? timeZone)
    {
        string? normalized = string.IsNullOrWhiteSpace(timeZone) ? null : timeZone.Trim();
        if (normalized?.Length > 100)
            throw new HubException("Timezone name is too long.");
        if (presence.SetTimeZone(Context.ConnectionId, normalized))
            await Clients.All.SendAsync("PresenceStatusChanged", ToPresence(presence.Snapshot(Username)));
    }

    /// <summary>Returns online status and last-seen metadata for the requested users.</summary>
    public IReadOnlyList<PresenceSnapshotDto> GetPresences(IReadOnlyCollection<string> users)
    {
        if (users.Count > 100)
            throw new HubException("Request at most 100 users.");
        return presence.Snapshots(users).Select(ToPresence).ToList();
    }

    public async Task<IReadOnlyList<VoicePeerDto>> JoinVoice(string roomName, string channelName)
    {
        var channel = await db.VoiceChannels.AsNoTracking()
            .Include(v => v.Room)
            .FirstOrDefaultAsync(v => v.Room.Name == roomName && v.Name == channelName)
            ?? throw new HubException("Voice channel does not exist.");

        string key = $"{roomName}:{channelName}";
        voicePresence.Join(Context.ConnectionId, key, Username);
        await Groups.AddToGroupAsync(Context.ConnectionId, VoiceGroup(roomName, channelName));
        await BroadcastVoicePresence(key);
        return voicePresence.PeersWithDetails(key)
            .Select(p => new VoicePeerDto(p.ConnectionId, p.User, p.Muted)).ToList();
    }

    public async Task LeaveVoice(string roomName, string channelName)
    {
        string? previous = voicePresence.Leave(Context.ConnectionId);
        if (previous is null) return;
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, VoiceGroup(roomName, channelName));
        await BroadcastVoicePresence(previous);
    }

    public async Task SetVoiceMuted(string roomName, string channelName, bool muted)
    {
        voicePresence.SetMuted(Context.ConnectionId, muted);
        await BroadcastVoicePresence($"{roomName}:{channelName}");
    }

    public async Task SendVoiceSignal(string roomName, string channelName, string targetConnectionId, string type, string payload)
    {
        if (!voicePresence.PeersInChannel(Context.ConnectionId, $"{roomName}:{channelName}")
            .Contains(targetConnectionId))
            throw new HubException("That user is not in this voice channel.");
        await Clients.Client(targetConnectionId).SendAsync("VoiceSignal", roomName, channelName, Context.ConnectionId, Username, type, payload);
    }

    private Task BroadcastVoicePresence(string key)
    {
        int colon = key.IndexOf(':');
        if (colon <= 0) return Task.CompletedTask;
        string room = key[..colon];
        string channel = key[(colon + 1)..];
        return Clients.Group(VoiceGroup(room, channel)).SendAsync(
            "VoicePresenceChanged", room, channel, voicePresence.UsersInChannel(key));
    }

    // ---------- Reading ----------

    /// <summary>Marks this connection as viewing a room and returns its members and latest messages.</summary>
    public async Task<JoinRoomResult> JoinRoom(string roomName)
    {
        var room = await db.Rooms.AsNoTracking().FirstOrDefaultAsync(r => r.Name == roomName)
            ?? throw new HubException($"Room '{roomName}' does not exist.");
        if (room.IsNsfw && !await IsAdult())
            throw new HubException("The #nsfw room is restricted to users 18 or older.");

        string? previous = presence.SetRoom(Context.ConnectionId, Username, room.Name);
        if (previous is not null && previous != room.Name)
            await BroadcastPresence(previous);
        await BroadcastPresence(room.Name);

        var history = await LoadPage(new Conversation(room, null, null), beforeId: null);
        return new JoinRoomResult(room.Name, presence.UsersInRoom(room.Name), history);
    }

    /// <summary>Marks this connection as not viewing any room (e.g. while it has a DM open).</summary>
    public async Task LeaveRoom()
    {
        string? previous = presence.SetRoom(Context.ConnectionId, Username, null);
        if (previous is not null)
            await BroadcastPresence(previous);
    }

    /// <summary>Returns a page of messages, newest last. Pass the oldest loaded id as beforeId to page back.</summary>
    public async Task<HistoryPage> GetHistory(string conversation, long? beforeId)
    {
        var conv = await ResolveConversation(conversation);
        return await LoadPage(conv, beforeId);
    }

    public async Task MarkConversationRead(string conversation, long throughMessageId)
    {
        var conv = await ResolveConversation(conversation);
        var messages = await MessageMapper.WithDetails(ConversationMessages(conv)
                .Where(m => m.Id <= throughMessageId && m.SenderId != UserId && m.DeletedAt == null))
            .OrderByDescending(m => m.Id)
            .Take(PageSize)
            .ToListAsync();
        await MarkRead(messages);
    }

    public async Task<IReadOnlyList<string>> GetSmartReplies(string conversation)
    {
        var conv = await ResolveConversation(conversation);
        string? encrypted = await ConversationMessages(conv)
            .Where(m => m.DeletedAt == null && (m.ExpiresAt == null || m.ExpiresAt > DateTime.UtcNow) && m.SenderId != UserId)
            .OrderByDescending(m => m.Id)
            .Select(m => m.EncryptedContent)
            .FirstOrDefaultAsync();
        return smartReplies.Suggest(encrypted is null ? "" : crypto.Decrypt(encrypted));
    }

    public async Task<string> AskAssistant(string conversation, string prompt)
    {
        EnsureNotFlooding();
        var conv = await ResolveConversation(conversation);
        prompt = (prompt ?? "").Trim();
        if (prompt.Length == 0)
            throw new HubException("Enter a question or message for the assistant.");
        if (prompt.Length > 1000)
            throw new HubException("Assistant prompts must be 1,000 characters or fewer.");

        var encryptedContext = await ConversationMessages(conv)
            .Where(m => m.DeletedAt == null && (m.ExpiresAt == null || m.ExpiresAt > DateTime.UtcNow))
            .OrderByDescending(m => m.Id)
            .Select(m => m.EncryptedContent)
            .Take(8)
            .ToListAsync();
        var context = encryptedContext.Select(crypto.Decrypt).Reverse().ToList();
        return smartReplies.Respond(prompt, context);
    }

    /// <summary>Returns the usernames the caller has exchanged direct messages with.</summary>
    public async Task<IReadOnlyList<string>> GetConversations()
    {
        int me = UserId;
        var sent = db.Messages.Where(m => m.RoomId == null && m.VoiceChannelId == null && m.SenderId == me).Select(m => m.Recipient!.Username);
        var received = db.Messages.Where(m => m.RoomId == null && m.VoiceChannelId == null && m.RecipientId == me).Select(m => m.Sender.Username);
        var names = await sent.Union(received).ToListAsync();
        return names.Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Case-insensitive search across all rooms and the caller's direct messages.
    /// Content is encrypted at rest, so recent messages are decrypted and matched in memory.
    /// </summary>
    public async Task<IReadOnlyList<MessageDto>> Search(string query)
    {
        query = (query ?? "").Trim();
        if (query.Length < 2)
            throw new HubException("Search for at least 2 characters.");
        if (query.Length > 100)
            query = query[..100];

        int me = UserId;
        var candidates = await db.Messages.AsNoTracking()
            .Where(m => m.DeletedAt == null && (m.ExpiresAt == null || m.ExpiresAt > DateTime.UtcNow) &&
                (m.RoomId != null || m.VoiceChannelId != null || m.SenderId == me || m.RecipientId == me))
            .OrderByDescending(m => m.Id)
            .Take(SearchScanLimit)
            .Select(m => new { m.Id, m.EncryptedContent })
            .ToListAsync();

        var ids = candidates
            .Where(c => crypto.Decrypt(c.EncryptedContent).Contains(query, StringComparison.OrdinalIgnoreCase))
            .Take(SearchResultLimit)
            .Select(c => c.Id)
            .ToList();

        var messages = await MessageMapper.WithDetails(db.Messages.Where(m => ids.Contains(m.Id)))
            .OrderByDescending(m => m.Id)
            .ToListAsync();
        return messages.Select(mapper.ToDto).ToList();
    }

    // ---------- Writing ----------

    /// <summary>Sends a message (optionally a reply and/or with an uploaded attachment) to a room or user.</summary>
    public async Task<MessageDto> SendMessage(SendMessageRequest request)
    {
        EnsureNotFlooding();
        var conv = await ResolveConversation(request.Conversation);
        int me = UserId;

        string text = (request.Content ?? "").Trim();
        if (text.Length > MaxMessageLength)
            throw new HubException($"Message is too long (max {MaxMessageLength} characters).");
        if (ContentModerationService.IsInappropriate(text))
            throw new HubException("Remove inappropriate language from your message.");

        if (request.AttachmentId is Guid attachmentId &&
            !await db.Attachments.AnyAsync(a => a.Id == attachmentId && a.UploaderId == me))
            throw new HubException("Attachment not found.");

        if (text.Length == 0 && request.AttachmentId is null)
            throw new HubException("Message can't be empty.");

        if (request.ReplyToId is long replyId &&
            !await ConversationMessages(conv).AnyAsync(m => m.Id == replyId))
            throw new HubException("The message you're replying to isn't in this conversation.");

        var message = new Message
        {
            RoomId = conv.Room?.Id,
            VoiceChannelId = conv.VoiceChannel?.Id,
            RecipientId = conv.Other?.Id,
            SenderId = me,
            EncryptedContent = crypto.Encrypt(text),
            SentAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(retentionOptions.Value.Days),
            ReplyToId = request.ReplyToId,
            AttachmentId = request.AttachmentId,
        };
        db.Messages.Add(message);
        await db.SaveChangesAsync();
        await CreateDeliveryReceipts(message.Id, conv, me);

        var dto = await LoadDto(message.Id);
        await Broadcast("MessageReceived", dto);
        return dto;
    }

    public async Task EditMessage(long messageId, string content)
    {
        EnsureNotFlooding();
        var message = await FindOwnMessage(messageId, "edit");

        string text = (content ?? "").Trim();
        if (text.Length == 0 && message.AttachmentId is null)
            throw new HubException("Message can't be empty. Delete it instead.");
        if (text.Length > MaxMessageLength)
            throw new HubException($"Message is too long (max {MaxMessageLength} characters).");
        if (ContentModerationService.IsInappropriate(text))
            throw new HubException("Remove inappropriate language from your message.");

        message.EncryptedContent = crypto.Encrypt(text);
        message.EditedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        await Broadcast("MessageUpdated", await LoadDto(messageId));
    }

    public async Task DeleteMessage(long messageId)
    {
        var message = await FindOwnMessage(messageId, "delete");

        message.DeletedAt = DateTime.UtcNow;
        message.EncryptedContent = crypto.Encrypt("");
        message.AttachmentId = null;
        await db.Reactions.Where(r => r.MessageId == messageId).ExecuteDeleteAsync();
        await db.SaveChangesAsync();

        await Broadcast("MessageUpdated", await LoadDto(messageId));
    }

    /// <summary>Adds the caller's reaction to a message, or removes it if it's already there.</summary>
    public async Task ToggleReaction(long messageId, string emoji)
    {
        EnsureNotFlooding();
        if (!MessageMapper.AllowedReactions.Contains(emoji))
            throw new HubException("That reaction isn't supported.");

        var message = await FindAccessibleMessage(messageId);
        if (message.DeletedAt is not null)
            throw new HubException("You can't react to a deleted message.");

        int me = UserId;
        var existing = await db.Reactions.FindAsync(messageId, me, emoji);
        if (existing is null)
            db.Reactions.Add(new Reaction { MessageId = messageId, UserId = me, Emoji = emoji });
        else
            db.Reactions.Remove(existing);
        await db.SaveChangesAsync();

        await Broadcast("MessageUpdated", await LoadDto(messageId));
    }

    /// <summary>Toggles whether an accessible message is pinned in its conversation.</summary>
    public async Task<MessageDto> TogglePin(long messageId)
    {
        var message = await FindAccessibleMessage(messageId);
        if (message.DeletedAt is not null)
            throw new HubException("You can't pin a deleted message.");

        message.Pinned = !message.Pinned;
        message.PinnedAt = message.Pinned ? DateTime.UtcNow : null;
        await db.SaveChangesAsync();

        var dto = await LoadDto(messageId);
        await Broadcast("MessageUpdated", dto);
        return dto;
    }

    /// <summary>Returns all pinned messages in a room or direct conversation.</summary>
    public async Task<IReadOnlyList<MessageDto>> GetPinnedMessages(string conversation)
    {
        var conv = await ResolveConversation(conversation);
        var messages = await MessageMapper.WithDetails(
                ConversationMessages(conv).Where(m => m.Pinned && m.DeletedAt == null))
            .OrderByDescending(m => m.PinnedAt)
            .Take(100)
            .ToListAsync();
        return messages.Select(mapper.ToDto).ToList();
    }

    /// <summary>Returns a thread root and all replies in its conversation.</summary>
    public async Task<IReadOnlyList<MessageDto>> GetThread(long messageId)
    {
        var message = await FindAccessibleMessage(messageId);
        var conversationMessage = message;
        long rootId = message.Id;

        for (int depth = 0; depth < 100 && message.ReplyToId is long parentId; depth++)
        {
            rootId = parentId;
            message = await db.Messages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == parentId)
                ?? throw new HubException("Thread not found.");
        }

        var conv = conversationMessage.VoiceChannelId is int voiceId
            ? new Conversation(null, null, await db.VoiceChannels.AsNoTracking().Include(v => v.Room).FirstAsync(v => v.Id == voiceId))
            : conversationMessage.RoomId is int roomId
                ? new Conversation(await db.Rooms.AsNoTracking().FirstAsync(r => r.Id == roomId), null, null)
                : new Conversation(null, await db.Users.AsNoTracking().FirstAsync(u =>
                    u.Id == (conversationMessage.SenderId == UserId
                        ? conversationMessage.RecipientId!.Value
                        : conversationMessage.SenderId)), null);

        var all = await MessageMapper.WithDetails(ConversationMessages(conv)).ToListAsync();
        var included = new HashSet<long> { rootId };
        bool changed;
        do
        {
            changed = false;
            foreach (var candidate in all)
                if (candidate.ReplyToId is long parentId && included.Contains(parentId) && included.Add(candidate.Id))
                    changed = true;
        } while (changed);

        return all.Where(m => included.Contains(m.Id))
            .OrderBy(m => m.Id)
            .Select(mapper.ToDto)
            .ToList();
    }

    /// <summary>Tells the other side of a conversation that the caller started or stopped typing.</summary>
    public async Task Typing(string conversation, bool isTyping)
    {
        if (conversation.StartsWith("voice:", StringComparison.Ordinal))
        {
            string[] parts = conversation.Split(':', 3);
            if (parts.Length == 3)
                await Clients.Group(VoiceGroup(parts[1], parts[2]))
                    .SendAsync("UserTyping", conversation, Username, isTyping);
        }
        else if (conversation.StartsWith("room:", StringComparison.Ordinal))
        {
            string room = conversation[5..];
            var targets = presence.ConnectionsInRoom(room).Where(c => c != Context.ConnectionId).ToList();
            if (targets.Count > 0)
                await Clients.Clients(targets).SendAsync("UserTyping", conversation, Username, isTyping);
        }
        else if (conversation.StartsWith("dm:", StringComparison.Ordinal))
        {
            string other = conversation[3..];
            if (!other.Equals(Username, StringComparison.OrdinalIgnoreCase))
                await Clients.User(other).SendAsync("UserTyping", $"dm:{Username}", Username, isTyping);
        }
    }

    // ---------- Helpers ----------

    private sealed record Conversation(Room? Room, User? Other, VoiceChannel? VoiceChannel);

    private async Task<bool> IsAdult()
    {
        DateTime? dob = await db.Users.AsNoTracking()
            .Where(u => u.Id == UserId)
            .Select(u => u.DateOfBirth)
            .FirstOrDefaultAsync();
        if (dob is not DateTime birthDate) return false;
        DateOnly birthday = DateOnly.FromDateTime(birthDate);
        DateOnly today = DateOnly.FromDateTime(DateTime.UtcNow);
        return birthday <= today.AddYears(-18);
    }

    private async Task<Conversation> ResolveConversation(string key)
    {
        key ??= "";
        if (key.StartsWith("voice:", StringComparison.Ordinal))
        {
            string[] parts = key.Split(':', 3);
            if (parts.Length != 3 || string.IsNullOrWhiteSpace(parts[1]) || string.IsNullOrWhiteSpace(parts[2]))
                throw new HubException("Unknown voice conversation.");
            var voice = await db.VoiceChannels.AsNoTracking()
                .Include(v => v.Room)
                .FirstOrDefaultAsync(v => v.Room.Name == parts[1] && v.Name == parts[2])
                ?? throw new HubException("Voice channel does not exist.");
            if (voice.Room.IsNsfw && !await IsAdult())
                throw new HubException("This NSFW voice channel is restricted to users 18 or older.");
            return new Conversation(null, null, voice);
        }

        if (key.StartsWith("room:", StringComparison.Ordinal))
        {
            string name = key[5..];
            var room = await db.Rooms.AsNoTracking().FirstOrDefaultAsync(r => r.Name == name)
                ?? throw new HubException($"Room '{name}' does not exist.");
            if (room.IsNsfw && !await IsAdult())
                throw new HubException("The #nsfw room is restricted to users 18 or older.");
            return new Conversation(room, null, null);
        }

        if (key.StartsWith("dm:", StringComparison.Ordinal))
        {
            string normalized = key[3..].Trim().ToUpperInvariant();
            var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.NormalizedUsername == normalized)
                ?? throw new HubException($"User '{key[3..]}' does not exist.");
            if (user.Id == UserId)
                throw new HubException("You can't send direct messages to yourself.");
            return new Conversation(null, user, null);
        }

        throw new HubException("Unknown conversation.");
    }

    private IQueryable<Message> ConversationMessages(Conversation conv)
    {
        if (conv.VoiceChannel is { } voice)
            return db.Messages.Where(m => m.VoiceChannelId == voice.Id &&
                (m.ExpiresAt == null || m.ExpiresAt > DateTime.UtcNow));

        if (conv.Room is { } room)
            return db.Messages.Where(m => m.RoomId == room.Id &&
                (m.ExpiresAt == null || m.ExpiresAt > DateTime.UtcNow));

        int me = UserId, other = conv.Other!.Id;
        return db.Messages.Where(m => m.RoomId == null &&
            (m.ExpiresAt == null || m.ExpiresAt > DateTime.UtcNow) &&
            ((m.SenderId == me && m.RecipientId == other) || (m.SenderId == other && m.RecipientId == me)));
    }

    private async Task<HistoryPage> LoadPage(Conversation conv, long? beforeId)
    {
        var query = ConversationMessages(conv);
        if (beforeId is long before)
            query = query.Where(m => m.Id < before);

        var page = await MessageMapper.WithDetails(query)
            .OrderByDescending(m => m.Id)
            .Take(PageSize + 1)
            .ToListAsync();

        bool hasMore = page.Count > PageSize;
        var selected = page.Take(PageSize).ToList();
        await MarkRead(selected);
        var ids = selected.Select(m => m.Id).ToArray();
        var messages = await MessageMapper.WithDetails(ConversationMessages(conv).Where(m => ids.Contains(m.Id)))
            .OrderBy(m => m.Id)
            .ToListAsync();
        return new HistoryPage(messages.Select(mapper.ToDto).ToList(), hasMore);
    }

    private async Task<MessageDto> LoadDto(long id) =>
        mapper.ToDto(await MessageMapper.WithDetails(db.Messages.Where(m => m.Id == id)).FirstAsync());

    private async Task CreateDeliveryReceipts(long messageId, Conversation conv, int senderId)
    {
        var recipients = new Dictionary<int, bool>();
        if (conv.Other is { } other)
        {
            bool online = presence.OnlineUsers().Contains(other.Username, StringComparer.OrdinalIgnoreCase);
            recipients[other.Id] = online;
        }
        else
        {
            IEnumerable<string> names = conv.VoiceChannel is { } voice
                ? voicePresence.UsersInChannel($"{voice.Room.Name}:{voice.Name}").Select(x => x.User)
                : presence.OnlineUsers();
            string[] onlineNames = names.Where(name => !name.Equals(Username, StringComparison.OrdinalIgnoreCase)).ToArray();
            var users = await db.Users
                .Where(u => onlineNames.Contains(u.Username))
                .Select(u => new { u.Id, u.Username })
                .ToListAsync();
            foreach (var user in users)
                recipients[user.Id] = true;
        }

        if (recipients.Count == 0)
            return;

        DateTime? deliveredAt = DateTime.UtcNow;
        foreach (var (userId, online) in recipients)
            db.MessageReceipts.Add(new MessageReceipt
            {
                MessageId = messageId,
                UserId = userId,
                DeliveredAt = online ? deliveredAt : null,
            });
        await db.SaveChangesAsync();
    }

    private async Task MarkRead(IReadOnlyList<Message> messages)
    {
        DateTime now = DateTime.UtcNow;
        var incoming = messages
            .Where(m => m.SenderId != UserId && m.DeletedAt == null && (m.ExpiresAt == null || m.ExpiresAt > now))
            .ToList();
        if (incoming.Count == 0)
            return;

        long[] ids = incoming.Select(m => m.Id).ToArray();
        var receipts = await db.MessageReceipts
            .Where(r => r.UserId == UserId && ids.Contains(r.MessageId))
            .ToDictionaryAsync(r => r.MessageId);
        var changed = new List<MessageReceipt>();
        foreach (var message in incoming)
        {
            if (!receipts.TryGetValue(message.Id, out var receipt))
            {
                receipt = new MessageReceipt
                {
                    MessageId = message.Id,
                    UserId = UserId,
                    DeliveredAt = now,
                    ReadAt = now,
                };
                db.MessageReceipts.Add(receipt);
                changed.Add(receipt);
                continue;
            }

            if (receipt.DeliveredAt is null || receipt.ReadAt is null)
            {
                receipt.DeliveredAt ??= now;
                receipt.ReadAt ??= now;
                changed.Add(receipt);
            }
        }

        if (changed.Count == 0)
            return;
        await db.SaveChangesAsync();

        var senders = incoming.ToDictionary(m => m.Id, m => m.Sender.Username);
        foreach (var receipt in changed)
        {
            string sender = senders[receipt.MessageId];
            await Clients.User(sender).SendAsync("MessageReceiptUpdated",
                new MessageReceiptUpdateDto(receipt.MessageId, Username, receipt.DeliveredAt, receipt.ReadAt));
        }
    }

    private async Task<Message> FindAccessibleMessage(long id)
    {
        int me = UserId;
        return await db.Messages.FirstOrDefaultAsync(m =>
                   m.Id == id && (m.ExpiresAt == null || m.ExpiresAt > DateTime.UtcNow) &&
                   (m.RoomId != null || m.VoiceChannelId != null || m.SenderId == me || m.RecipientId == me))
               ?? throw new HubException("Message not found.");
    }

    private async Task<Message> FindOwnMessage(long id, string action)
    {
        var message = await FindAccessibleMessage(id);
        if (message.SenderId != UserId)
            throw new HubException($"You can only {action} your own messages.");
        if (message.DeletedAt is not null)
            throw new HubException("That message was deleted.");
        return message;
    }

    private Task Broadcast(string eventName, MessageDto dto) => dto.VoiceChannel is not null
        ? Clients.Group(VoiceGroup(dto.VoiceRoom!, dto.VoiceChannel)).SendAsync(eventName, dto)
        : dto.Room is not null
            ? Clients.Group(RoomGroup(dto.Room)).SendAsync(eventName, dto)
            : Clients.Users(dto.Sender, dto.Recipient!).SendAsync(eventName, dto);

    private Task BroadcastPresence(string room) =>
        Clients.All.SendAsync("PresenceChanged", room, presence.UsersInRoom(room));

    private static PresenceSnapshotDto ToPresence(PresenceSnapshot snapshot) =>
        new(snapshot.User, snapshot.Status, snapshot.LastSeen is { } seen
            ? DateTime.SpecifyKind(seen, DateTimeKind.Utc)
            : null,
            snapshot.TimeZone);

    private void EnsureNotFlooding()
    {
        if (!rateLimiter.TryAcquire(Username))
            throw new HubException("You're sending too fast. Wait a moment and try again.");
    }
}
