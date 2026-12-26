using Microsoft.AspNetCore.Identity;
using TicketWeave.Server.Domain;

namespace TicketWeave.Server.Data;

public sealed class ServerState
{
    public int Id { get; init; } = 1;
    /// <summary>True once the fictional sample tickets were loaded.</summary>
    public bool DemoData { get; set; }
    /// <summary>The last complete run of the directory connector. People from the directory lose access when it gets too old.</summary>
    public DateTimeOffset? LastDirectoryRunAt { get; set; }
    /// <summary>Security ID of the first domain that was accepted. Lists from any other domain are refused.</summary>
    public string? DirectoryDomain { get; set; }
    /// <summary>The newest list that was worked on. Whatever comes before it is too late.</summary>
    public long DirectorySequence { get; set; }
}

public sealed class AppUser : IdentityUser<Guid>
{
    public required string DisplayName { get; set; }
    public UserRole Role { get; set; }
    /// <summary>Blocked by an administrator here.</summary>
    public bool Disabled { get; set; }
    /// <summary>Someone else knows the password, because an administrator set it. Until it is changed, nothing else is possible.</summary>
    public bool MustChangePassword { get; set; }
    /// <summary>Where the account comes from. The connector decides name and role of directory accounts.</summary>
    public AccountSource Source { get; init; }
    /// <summary>Blocked, expired or without a role where the account comes from. Separate, so that neither side can lift the other's block.</summary>
    public bool DirectoryBlocked { get; set; }
    /// <summary>Either of the two, computed by the database. This is what every access check uses.</summary>
    public bool Blocked { get; private set; }
    /// <summary>Raised when an administrator changes the account, so that a dialog that is out of date cannot overwrite it.</summary>
    public int Version { get; set; } = 1;
    /// <summary>Stands in as the requester of integration tickets. Has no password and cannot sign in.</summary>
    public bool IsService { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

/// <summary>One sign-in. It ends when it expires, is revoked, or the user's security stamp changes.</summary>
public sealed class UserSession
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid UserId { get; init; }
    public AppUser User { get; init; } = null!;
    public required string SecurityStamp { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    /// <summary>Set if someone else vouched for this person. Such a session is short and has to be confirmed again and again.</summary>
    public IdentityProvider? Provider { get; init; }
    /// <summary>The settings under which that happened. With others, for example another tenant, the session is over.</summary>
    public string? ProviderSettings { get; init; }
}

public sealed class Ticket
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public int Number { get; init; }
    /// <summary>"TK-1001", computed by the database so it can be searched with an index.</summary>
    public string DisplayNumber { get; private set; } = "";
    public required string Subject { get; init; }
    public required string Description { get; init; }
    public Guid RequesterId { get; init; }
    public AppUser Requester { get; init; } = null!;
    public Guid? AssigneeId { get; set; }
    public AppUser? Assignee { get; set; }
    public TicketState State { get; set; }
    public TicketPriority Priority { get; set; }
    public TicketType Type { get; init; }
    public TicketCategory Category { get; init; }
    public TicketSource Source { get; init; }
    /// <summary>Free label for a device in another system. Shown to staff as text and never resolved.</summary>
    public string? DeviceReference { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; set; }
    /// <summary>What requesters see as "updated". An internal note must not move it, or it would reveal the note.</summary>
    public DateTimeOffset PublicUpdatedAt { get; set; }
    /// <summary>Concurrency token for field changes. Comments do not raise it, because they cannot overwrite anything.</summary>
    public int Version { get; set; } = 1;
    public List<TicketReference> References { get; init; } = [];
}

/// <summary>Timeline and history in one. The server's database role can add rows but not change or delete them.</summary>
public sealed class TicketEvent
{
    public Guid Id { get; init; } = Guid.NewGuid();
    /// <summary>Order only. Not in the API, because gaps would reveal internal events.</summary>
    public long Sequence { get; private set; }
    public Guid TicketId { get; init; }
    public Ticket Ticket { get; init; } = null!;
    public DateTimeOffset At { get; init; }
    public Guid ActorId { get; init; }
    /// <summary>Names are copied, so history still reads the same after someone is renamed.</summary>
    public required string ActorName { get; init; }
    public TicketEventKind Kind { get; init; }
    public bool IsPublic { get; init; }
    public string? Body { get; init; }
    public string? OldValue { get; init; }
    public string? NewValue { get; init; }
}

public sealed class AuditEvent
{
    public long Id { get; private set; }
    public DateTimeOffset At { get; init; }
    public Guid? ActorId { get; init; }
    public required string Actor { get; init; }
    public required string Action { get; init; }
    public required string TargetType { get; init; }
    public string? TargetId { get; init; }
    public required string Outcome { get; init; }
    public required string DetailsJson { get; init; }
}

/// <summary>
/// A connection to another product. The four products are listed from the start without a key. Those rows are no connections
/// yet, only what the page shows as not configured.
/// </summary>
public sealed class Integration
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public IntegrationType Type { get; init; }
    public required string Name { get; init; }
    public bool Enabled { get; set; }
    public Guid ServiceUserId { get; init; }
    public AppUser ServiceUser { get; init; } = null!;
    /// <summary>The key itself is shown once and not kept. Null: never connected, or retired.</summary>
    public byte[]? KeyHash { get; set; }
    public DateTimeOffset? KeyCreatedAt { get; set; }
    /// <summary>An administrator removed the connection, for good. Its tickets still name it.</summary>
    public DateTimeOffset? RetiredAt { get; set; }
    /// <summary>The last time an event was turned away because the connection had made too many new tickets.</summary>
    public DateTimeOffset? LimitReachedAt { get; set; }
    /// <summary>Raised with every change by an administrator, so that a page that is out of date cannot undo a newer one.</summary>
    public int Version { get; set; } = 1;
}

/// <summary>Links a ticket to one item in another system.</summary>
public sealed class TicketReference
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid TicketId { get; init; }
    public Guid IntegrationId { get; init; }
    public Integration Integration { get; init; } = null!;
    public required string ExternalReference { get; init; }
    public string? AssetReference { get; set; }
    public required string ContextJson { get; set; }
    public DateTimeOffset LastObservedAt { get; set; }
}

/// <summary>Links an account to a permanent ID elsewhere. Names and email addresses are never used for that.</summary>
public sealed class ExternalIdentity
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public IdentityProvider Provider { get; init; }
    /// <summary>Active Directory: objectGUID. Entra ID: tenant and object ID.</summary>
    public required string Subject { get; init; }
    /// <summary>Windows security ID. Links the same person in Active Directory and Entra ID.</summary>
    public string? SecurityId { get; set; }
    public Guid UserId { get; init; }
    public AppUser User { get; init; } = null!;
}

/// <summary>
/// The newest decision of Entra ID about a person, so that an older answer that arrives late gives nothing back. Kept for a
/// day, much longer than an answer can take. Also about people without an account, so the key is a hash and names nobody.
/// </summary>
public sealed class EntraDecision
{
    public required string Key { get; init; }
    public DateTimeOffset DecidedAt { get; set; }
    /// <summary>Null: no access.</summary>
    public UserRole? Role { get; set; }
    public DateTimeOffset SeenAt { get; set; }
}

/// <summary>
/// What the connector handed in. Its database login can add rows here and nothing else. The server decides what happens.
/// </summary>
public sealed class DirectorySnapshot
{
    public Guid Id { get; init; }
    /// <summary>Order and time come from the database, not from the connector.</summary>
    public long Sequence { get; private set; }
    public DateTimeOffset ReceivedAt { get; private set; }
    /// <summary>Only look, change nothing.</summary>
    public bool Trial { get; init; }
    public string? ErrorCode { get; init; }
    public string? Domain { get; init; }
    /// <summary>Removed as soon as nothing depends on it any more.</summary>
    public string? PeopleJson { get; set; }
    public Guid? RunId { get; set; }
}

/// <summary>What the server made of a list.</summary>
public sealed class DirectoryRun
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public long Sequence { get; private set; }
    public Guid SnapshotId { get; set; }
    /// <summary>When the list was handed in, or last confirmed word for word. Decides how long rights last.</summary>
    public DateTimeOffset ReceivedAt { get; set; }
    /// <summary>When the server worked on it. Decides what counts as the last 24 hours.</summary>
    public DateTimeOffset FinishedAt { get; init; }
    public bool Trial { get; init; }
    /// <summary>Stopped means: waits for an approval, as long as it is the newest.</summary>
    public DirectoryOutcome Outcome { get; set; }
    public string? ErrorCode { get; init; }
    public int Found { get; init; }
    /// <summary>People from the directory with rights before this run.</summary>
    public int Active { get; init; }
    /// <summary>How many more or fewer of them there are after it.</summary>
    public int ActiveChange { get; init; }
    public int Changes { get; init; }
    public int Conflicts { get; init; }
    /// <summary>People, not changes: who lost access or the agent role, who lost the agent role, who became an agent.</summary>
    public int Losses { get; init; }
    public int LostAgents { get; init; }
    public int NewAgents { get; init; }
    public required string ChangesJson { get; init; }
    public required string PlanHash { get; init; }
    public required string ListHash { get; init; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public string? ApprovedBy { get; set; }
}

public sealed class IntegrationEvent
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid IntegrationId { get; init; }
    public required string EventId { get; init; }
    public required byte[] ContentHash { get; init; }
    public Guid TicketId { get; init; }
    public DateTimeOffset ReceivedAt { get; init; }
}
