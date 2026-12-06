namespace VesperaHub.Server.Services;

/// <summary>Provides private, local-only reply suggestions without sending chat content elsewhere.</summary>
public sealed class SmartReplyService
{
    public IReadOnlyList<string> Suggest(string latestMessage)
    {
        string text = latestMessage.Trim();
        if (text.Length == 0)
            return ["How's it going?", "Could you tell me more?", "Thanks for the update!"];
        if (text.Contains('?'))
            return ["That's a good question. Let me think about it.", "Could you share a little more context?", "I'll look into this and get back to you."];
        if (ContainsAny(text, "thank", "thanks", "thx"))
            return ["You're welcome!", "Happy to help.", "Anytime!"];
        if (ContainsAny(text, "hello", "hey", "hi "))
            return ["Hey! How can I help?", "Hi there!", "Hello! Good to hear from you."];
        if (ContainsAny(text, "sorry", "apolog"))
            return ["No worries.", "Thanks for letting me know.", "It's all good."];
        return ["Sounds good!", "Thanks for sharing that.", "Could you tell me a little more?"];
    }

    public string Respond(string prompt, IReadOnlyList<string> recentMessages)
    {
        string text = prompt.Trim();
        if (text.Length == 0)
            return "Ask me a question or share what you'd like help with.";
        if (text.Contains('?'))
            return "I can help think this through. Could you share a little more context about what you're trying to do?";
        if (ContainsAny(text, "summarize", "summary", "recap"))
        {
            string context = string.Join(" ", recentMessages.TakeLast(3)).Trim();
            return context.Length == 0
                ? "There isn't enough recent conversation to summarize yet."
                : $"Recent conversation: {Truncate(context, 240)}";
        }
        if (ContainsAny(text, "thank", "thanks"))
            return "You're welcome! Let me know if there's anything else I can help with.";
        return "Thanks for sharing. What would you like to explore next?";
    }

    private static bool ContainsAny(string text, params string[] values) =>
        values.Any(value => text.Contains(value, StringComparison.OrdinalIgnoreCase));

    private static string Truncate(string text, int length) =>
        text.Length <= length ? text : text[..length] + "…";
}
