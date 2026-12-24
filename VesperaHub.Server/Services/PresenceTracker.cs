namespace VesperaHub.Server.Services;

/// <summary>
/// Tracks which user owns each SignalR connection and which room that connection is viewing.
/// A user can have several connections (e.g. two browser tabs).
/// </summary>
public sealed class PresenceTracker
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (string User, string? Room, string Status, string? TimeZone)> _connections = new();
    private readonly Dictionary<string, DateTime> _lastSeen = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _timeZones = new(StringComparer.OrdinalIgnoreCase);

    public const string Available = "Available";
    public const string Away = "Away";
    public const string Busy = "Busy";
    public const string Offline = "Offline";
    public static readonly IReadOnlySet<string> AllowedStatuses =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Available, Away, Busy, Offline };

    public void Connect(string connectionId, string user)
    {
        lock (_lock) _connections[connectionId] = (user, null, Available, null);
    }

    /// <summary>Removes the connection and returns the room it was viewing, if any.</summary>
    public string? Disconnect(string connectionId)
    {
        lock (_lock)
        {
            if (!_connections.Remove(connectionId, out var entry))
                return null;

            if (!_connections.Values.Any(c => c.User.Equals(entry.User, StringComparison.OrdinalIgnoreCase)))
                _lastSeen[entry.User] = DateTime.UtcNow;
            return entry.Room;
        }
    }

    /// <summary>Sets the room the connection is viewing (null for none) and returns the previous one.</summary>
    public string? SetRoom(string connectionId, string user, string? room)
    {
        lock (_lock)
        {
            string? previous = _connections.TryGetValue(connectionId, out var entry) ? entry.Room : null;
            _connections[connectionId] = (user, room, entry.Status, entry.TimeZone);
            return previous;
        }
    }

    public bool SetStatus(string connectionId, string status)
    {
        lock (_lock)
        {
            if (!_connections.TryGetValue(connectionId, out var entry))
                return false;
            _connections[connectionId] = (entry.User, entry.Room, status, entry.TimeZone);
            return true;
        }
    }

    public bool SetTimeZone(string connectionId, string? timeZone)
    {
        lock (_lock)
        {
            if (!_connections.TryGetValue(connectionId, out var entry))
                return false;
            _connections[connectionId] = (entry.User, entry.Room, entry.Status, timeZone);
            if (!string.IsNullOrWhiteSpace(timeZone))
                _timeZones[entry.User] = timeZone;
            return true;
        }
    }

    public PresenceSnapshot Snapshot(string user)
    {
        lock (_lock)
        {
            var connections = _connections.Values
                .Where(c => c.User.Equals(user, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (connections.Count == 0)
            {
                _lastSeen.TryGetValue(user, out var seen);
                _timeZones.TryGetValue(user, out var savedTimeZone);
                return new PresenceSnapshot(user, Offline, seen == default ? null : seen, savedTimeZone);
            }

            string status = connections.First().Status;
            if (connections.Any(c => c.Status.Equals(Away, StringComparison.OrdinalIgnoreCase)))
                status = Away;
            else if (connections.Any(c => c.Status.Equals(Busy, StringComparison.OrdinalIgnoreCase)))
                status = Busy;
            string? timeZone = connections
                .Select(c => c.TimeZone)
                .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
            return new PresenceSnapshot(user, status, null, timeZone);
        }
    }

    public IReadOnlyList<PresenceSnapshot> Snapshots(IReadOnlyCollection<string> users)
    {
        lock (_lock)
        {
            return users.Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(SnapshotLocked)
                .ToList();
        }
    }

    private PresenceSnapshot SnapshotLocked(string user)
    {
        var connections = _connections.Values
            .Where(c => c.User.Equals(user, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (connections.Count == 0)
        {
            _lastSeen.TryGetValue(user, out var seen);
            _timeZones.TryGetValue(user, out var savedTimeZone);
            return new PresenceSnapshot(user, Offline, seen == default ? null : seen, savedTimeZone);
        }

        string status = connections.First().Status;
        if (connections.Any(c => c.Status.Equals(Away, StringComparison.OrdinalIgnoreCase)))
            status = Away;
        else if (connections.Any(c => c.Status.Equals(Busy, StringComparison.OrdinalIgnoreCase)))
            status = Busy;
        string? timeZone = connections
            .Select(c => c.TimeZone)
            .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
        return new PresenceSnapshot(user, status, null, timeZone);
    }

    public IReadOnlyList<string> AllConnections()
    {
        lock (_lock) return _connections.Keys.ToList();
    }

    public IReadOnlyList<string> ConnectionsInRoom(string room)
    {
        lock (_lock)
        {
            return _connections.Where(c => c.Value.Room == room).Select(c => c.Key).ToList();
        }
    }

    public IReadOnlyList<string> UsersInRoom(string room)
    {
        lock (_lock)
        {
            return _connections.Values
                .Where(c => c.Room == room)
                .Select(c => c.User)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public IReadOnlyList<string> OnlineUsers()
    {
        lock (_lock)
        {
            return _connections.Values
                .Select(c => c.User)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public int CountInRoom(string room) => UsersInRoom(room).Count;
}

public sealed record PresenceSnapshot(string User, string Status, DateTime? LastSeen, string? TimeZone);
