using System.Text.RegularExpressions;

namespace TicketWeave.Server.Domain;

/// <summary>The rules that need no database.</summary>
public static partial class TicketRules
{
    public const int SubjectLength = 120;
    public const int TextLength = 10_000;
    public const int ReferenceLength = 128;

    private static readonly Dictionary<TicketState, TicketState[]> Transitions = new()
    {
        [TicketState.Open] = [TicketState.InProgress, TicketState.Waiting, TicketState.Resolved],
        [TicketState.InProgress] = [TicketState.Open, TicketState.Waiting, TicketState.Resolved],
        [TicketState.Waiting] = [TicketState.Open, TicketState.InProgress, TicketState.Resolved],
        [TicketState.Resolved] = [TicketState.Open],
    };

    public static IReadOnlyList<TicketState> Next(TicketState from) => Transitions[from];
    public static bool CanMove(TicketState from, TicketState to) => Transitions[from].Contains(to);

    /// <summary>
    /// The only list of event kinds a requester may see. A new kind is internal until it is added here.
    /// </summary>
    public static bool IsPublic(TicketEventKind kind) => kind is TicketEventKind.Created or TicketEventKind.PublicReply
        or TicketEventKind.StateChanged or TicketEventKind.AssigneeChanged or TicketEventKind.PriorityChanged;

    /// <summary>Trims one line of text. Returns null when nothing is left or it holds control characters.</summary>
    public static string? CleanLine(string? text)
    {
        var trimmed = text?.Trim();
        return string.IsNullOrEmpty(trimmed) || trimmed.Any(char.IsControl) ? null : trimmed;
    }

    /// <summary>Same for text with line breaks and tabs.</summary>
    public static string? CleanText(string? text)
    {
        var trimmed = text?.ReplaceLineEndings("\n").Trim();
        return string.IsNullOrEmpty(trimmed) || trimmed.Any(c => char.IsControl(c) && c is not ('\n' or '\t')) ? null : trimmed;
    }

    /// <summary>External references are opaque names. The character list leaves out "/", so a reference is never a URL.</summary>
    public static bool IsReference(string? text) => text is not null && Reference().IsMatch(text);

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._:#-]{0,127}\z")] private static partial Regex Reference();
}
