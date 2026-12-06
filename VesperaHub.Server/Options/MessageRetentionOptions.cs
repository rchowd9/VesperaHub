namespace VesperaHub.Server.Options;

public sealed class MessageRetentionOptions
{
    public const string SectionName = "MessageRetention";
    public int Days { get; set; } = 7;
}
