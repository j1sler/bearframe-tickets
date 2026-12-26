import type { Draft, Ticket } from "./model";

export type Filter = {
  Status: string;
  Assignee: string;
  Priority: string;
  Type: string;
};
export type Query = {
  page: string;
  q: string;
  filter: Filter;
  sort: string;
  pages: number;
};
export type Change = "state" | "priority" | "owner";
export type Activity = {
  id: string;
  subject: string;
  kind: string;
  text: string;
  time: number;
};
export type Role = "Requester" | "Agent" | "Administrator";
export type Account = {
  id: string;
  username: string;
  name: string;
  role: Role;
  disabled: boolean;
  /** Who decides name, role and part of the access, if not we. */
  from?: "Directory" | "Microsoft";
  /** False: there is no way to sign in for this kind of account at the moment. */
  canSignIn: boolean;
  blockedThere: boolean;
  version: number;
  created: number;
};
export type DirectoryRun = {
  id: string;
  time: number;
  trial: boolean;
  outcome: "done" | "stopped" | "failed";
  error?: string;
  found: number;
  /** People with rights before this run. */
  active: number;
  changes: number;
  conflicts: number;
  /** People, not changes. */
  losses: number;
  newAgents: number;
  approvedBy?: string;
};
export type DirectoryChange = {
  kind: string;
  username: string;
  name: string;
  detail?: string;
};
export type Directory = {
  good?: number;
  expires?: number;
  active: number;
  canSignIn: boolean;
  runs: DirectoryRun[];
  waiting?: DirectoryRun;
};
/** For administrators in API mode. */
export type Accounts = {
  /** The signed-in administrator. */
  self: string;
  list: (
    text: string,
    pages: number,
    signal: AbortSignal,
  ) => Promise<{ items: Account[]; total: number }>;
  create: (
    account: Pick<Account, "username" | "name" | "role">,
    password: string,
  ) => Promise<unknown>;
  update: (
    account: Account,
    changes: Partial<Pick<Account, "name" | "role" | "disabled">>,
  ) => Promise<unknown>;
  reset: (account: Account, password: string) => Promise<unknown>;
  directory: (signal: AbortSignal) => Promise<Directory>;
  directoryChanges: (
    run: string,
    page: number,
    signal: AbortSignal,
  ) => Promise<{ items: DirectoryChange[]; total: number }>;
  approve: (run: string) => Promise<unknown>;
};
export type Module = {
  type: string;
  name: string;
  /** False: there is no connection to this product. */
  configured: boolean;
  enabled: boolean;
  /** The last time a message had to wait, because there had been too many new tickets. */
  limited?: number;
  /** Whether the server accepts messages from other products at all. The same for every one of them. */
  eventsAllowed: boolean;
};
/** A way for another product to hand in events. */
export type Connection = {
  id: string;
  name: string;
  enabled: boolean;
  version: number;
  keyCreated: number;
  last?: number;
  limited?: number;
};
/** For administrators in API mode. */
export type Connections = {
  list: (signal: AbortSignal) => Promise<Connection[]>;
  /** These two answer with the new key. It cannot be read again. */
  create: (name: string) => Promise<string>;
  renew: (connection: Connection) => Promise<string>;
  turn: (connection: Connection, on: boolean) => Promise<unknown>;
  retire: (connection: Connection) => Promise<unknown>;
};

/** What the screens need. Implemented by demo.ts in memory and by api.ts with the server. */
export type Store = {
  api: boolean;
  /** False for requesters. This only decides what is shown. The server checks every request itself. */
  staff: boolean;
  me: string;
  role: string;
  label: string;
  owners: string[];
  results: Ticket[];
  total: number;
  loading: boolean;
  problem: string;
  dismiss: () => void;
  count: (view: string) => number;
  activity: Activity[];
  ticket?: Ticket;
  /** The ticket that was named in the address of this page, for example by a link in BearFrame Monitor. */
  linked?: string;
  modules: Module[];
  connections?: Connections;
  requesters?: (text: string) => Promise<string[]>;
  create: (draft: Draft) => Promise<unknown>;
  change: (ticket: Ticket, key: Change, value: string) => Promise<unknown>;
  comment: (ticket: Ticket, text: string, note: boolean) => Promise<unknown>;
  older?: () => void;
  simulate?: (source: "Monitor" | "Software Center") => string;
  signOut?: () => void;
  accounts?: Accounts;
  /** When the sign-in ends, if Microsoft has to confirm it before that. */
  ends?: number;
  extend?: () => void;
  /** Something an administrator has to take care of. */
  warning?: string;
  changePassword?: (current: string, next: string) => Promise<unknown>;
  /** A short confirmation, shown until the next step. */
  notice?: string;
  tell?: (text: string) => void;
};
export type UseStore = (query: Query, open: string) => Store;

declare global {
  /** From package.json, set by vite.config.mjs. */
  const __VERSION__: string;
}
