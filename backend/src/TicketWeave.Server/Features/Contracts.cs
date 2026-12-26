using System.ComponentModel.DataAnnotations;
using TicketWeave.Server.Domain;

namespace TicketWeave.Server.Features;

public sealed record Page<T>(IReadOnlyList<T> Items, int PageNumber, int PageSize, int Total);
public sealed record ServerMeta(string ApiVersion, string ServerVersion, bool DemoData);

// Session
public sealed record SignInRequest(
    [property: Required, StringLength(64)] string Username,
    [property: Required, StringLength(256)] string Password);
public sealed record ChangePasswordRequest(
    [property: Required, StringLength(256)] string CurrentPassword,
    [property: Required, StringLength(256, MinimumLength = 14)] string NewPassword);
/// <summary>MustChangePassword: an administrator set the password. Until it is changed, everything else answers password_change_required.</summary>
public sealed record CurrentUser(Guid Id, string DisplayName, UserRole Role, bool MustChangePassword);
/// <summary>
/// User and session are null before sign-in. Session and token change with every sign-in. FromMicrosoft: this session has to
/// be confirmed before it expires. Microsoft: whether this server offers it.
/// </summary>
public sealed record SessionInfo(CurrentUser? User, Guid? SessionId, DateTimeOffset? ExpiresAt, bool FromMicrosoft, MicrosoftSignIn Microsoft, string CsrfToken);

// Accounts
public sealed record CreateUserRequest(
    [property: Required, RegularExpression("^[a-z0-9][a-z0-9._-]{2,63}$")] string Username,
    [property: Required, StringLength(80)] string DisplayName,
    UserRole Role,
    [property: Required, StringLength(256, MinimumLength = 14)] string Password);
/// <summary>Version is the one from the list. Fields left out stay as they are.</summary>
public sealed record UpdateUserRequest(int Version, [property: StringLength(80)] string? DisplayName = null, UserRole? Role = null, bool? Disabled = null);
public sealed record SetPasswordRequest(int Version, [property: Required, StringLength(256, MinimumLength = 14)] string Password);
/// <summary>CanSignIn: whether there is a way to sign in for this kind of account at all. Blocks are separate.</summary>
public sealed record UserInfo(Guid Id, string Username, string DisplayName, UserRole Role, bool Disabled, AccountSource Source, bool CanSignIn, bool DirectoryBlocked, int Version, DateTimeOffset CreatedAt);
public sealed record PersonRef(Guid Id, string DisplayName);
public sealed record Person(Guid Id, string DisplayName, string Username);
public sealed record AuditEntry(long Id, DateTimeOffset At, string Actor, string Action, string TargetType, string? TargetId, string Outcome, IReadOnlyDictionary<string, string> Details);

/// <summary>For administrators. Without HTTPS there is no time. RenewalFailed: a newer file is there, but cannot be used.</summary>
public sealed record CertificateInfo(bool Https, DateTimeOffset? ExpiresAt, bool RenewalFailed);

// Directory
public sealed record DirectoryChange(DirectoryChangeKind Kind, string Username, string Name, string? Detail = null);
/// <summary>Changes and conflicts count events. Active (before the run), Losses and NewAgents count people.</summary>
public sealed record DirectoryRunInfo(Guid Id, DateTimeOffset FinishedAt, bool Trial, DirectoryOutcome Outcome, string? ErrorCode,
    int Found, int Active, int Changes, int Conflicts, int Losses, int NewAgents, DateTimeOffset? ApprovedAt, string? ApprovedBy);
/// <summary>ExpiresAt is when people from the directory lose access unless a run succeeds before. Waiting is the run that needs an approval.</summary>
public sealed record DirectoryStatus(DateTimeOffset? LastGoodRunAt, DateTimeOffset? ExpiresAt, int Active, int Blocked, bool CanSignIn, IReadOnlyList<DirectoryRunInfo> Runs, DirectoryRunInfo? Waiting);

// Tickets
public sealed record TicketSummary(
    Guid Id, string Number, string Subject, PersonRef Requester, PersonRef? Assignee, TicketState State, TicketPriority Priority,
    TicketType Type, TicketCategory Category, TicketSource Source, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
/// <summary>Staff is null for requesters.</summary>
public sealed record TicketDetail(TicketSummary Summary, string Description, StaffDetail? Staff);
/// <summary>Everything only agents and administrators may see.</summary>
public sealed record StaffDetail(int Version, IReadOnlyList<TicketState> AllowedStates, string? DeviceReference, IReadOnlyList<ExternalReference> References);
/// <summary>Plain text from another system. Never a link to open or an address to call.</summary>
public sealed record ExternalReference(
    string Integration, IntegrationType Type, bool IntegrationEnabled, string Reference, string? AssetReference,
    IReadOnlyDictionary<string, string> Context, DateTimeOffset LastObservedAt);
/// <summary>Priority, requester, assignee and device reference may be set by staff only.</summary>
public sealed record CreateTicketRequest(
    [property: Required, StringLength(TicketRules.SubjectLength)] string Subject,
    [property: Required, StringLength(TicketRules.TextLength)] string Description,
    TicketType Type,
    TicketCategory Category,
    TicketPriority? Priority = null,
    Guid? RequesterId = null,
    Guid? AssigneeId = null,
    [property: StringLength(TicketRules.ReferenceLength)] string? DeviceReference = null);
/// <summary>Fields left out stay as they are. An empty device reference removes it.</summary>
public sealed record UpdateTicketRequest(
    int Version,
    TicketState? State = null,
    TicketPriority? Priority = null,
    Guid? AssigneeId = null,
    bool Unassign = false,
    [property: StringLength(TicketRules.ReferenceLength)] string? DeviceReference = null);
public sealed record AddCommentRequest([property: Required, StringLength(TicketRules.TextLength)] string Body, bool Internal);
public sealed record TimelineEntry(Guid Id, DateTimeOffset At, string Actor, TicketEventKind Kind, bool Internal, string? Body, string? OldValue, string? NewValue);
public sealed record Timeline(IReadOnlyList<TimelineEntry> Items, bool HasMore);
public sealed record TicketCounts(int All, int Mine, int Open, int Unassigned, int Urgent, int Waiting, int Resolved);
public sealed record ActivityEntry(Guid TicketId, string TicketNumber, string Subject, TimelineEntry Entry);

// Other products
/// <summary>Configured: there is a connection. LimitReachedAt: the last time one of its events had to wait because it had made too many new tickets.
/// EventsAllowed: whether this server accepts events at all, also from what is enabled. The same for every product.</summary>
public sealed record IntegrationInfo(IntegrationType Type, string Name, bool Enabled, bool Configured, DateTimeOffset? LimitReachedAt, bool EventsAllowed);
public sealed record ConnectionDetail(Guid Id, IntegrationType Type, string Name, bool Enabled, int Version, DateTimeOffset KeyCreatedAt, DateTimeOffset? LastEventAt, DateTimeOffset? LimitReachedAt);
public sealed record CreateConnectionRequest(IntegrationType Type, [property: Required, StringLength(80)] string Name);
/// <summary>Version is the one from the list.</summary>
public sealed record UpdateConnectionRequest(int Version, bool Enabled);
public sealed record NewKeyRequest(int Version);
/// <summary>The only answer with a key in it. The server cannot show it again.</summary>
public sealed record ConnectionKey(ConnectionDetail Connection, string Key);
/// <summary>For the program that sent an event. TicketPath belongs to the address where the event was sent.</summary>
public sealed record EventReceipt(IntakeOutcome Outcome, string TicketNumber, Guid TicketId, string TicketPath);
