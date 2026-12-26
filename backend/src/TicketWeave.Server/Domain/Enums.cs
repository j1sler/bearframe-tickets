namespace TicketWeave.Server.Domain;

public enum UserRole { Requester, Agent, Admin }
public enum TicketState { Open, InProgress, Waiting, Resolved }
/// <summary>Most important first. Sorting relies on this order.</summary>
public enum TicketPriority { Urgent, High, Normal, Low }
public enum TicketType { Incident, Request }
public enum TicketCategory { Network, Hardware, Access, Software, Workplace }
/// <summary>How a ticket came in. Set by the server, never by the client.</summary>
public enum TicketSource { Portal, Manual, Integration }
public enum TicketEventKind { Created, PublicReply, InternalNote, StateChanged, AssigneeChanged, PriorityChanged, DeviceReferenceChanged, IntegrationEvent }
public enum IntegrationType { Endpoint, Monitor, Security, SoftwareCenter }
/// <summary>Test: the button leads to a throwaway sign-in server and not to Microsoft.</summary>
public enum MicrosoftSignIn { Off, On, Test }
/// <summary>Who decides about an account: we, the Active Directory connector, or Entra ID at every sign-in.</summary>
public enum AccountSource { Local, Directory, EntraId }
public enum IdentityProvider { ActiveDirectory, EntraId }
public enum DirectoryOutcome { Done, Stopped, Failed }
public enum DirectoryChangeKind { Create, Rename, Role, Block, Unblock, Conflict }
