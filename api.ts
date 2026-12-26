import { useCallback, useEffect, useRef, useState } from "react";
import { owners, type Draft, type Entry, type Ticket } from "./model";
import type {
  Account,
  Activity,
  Connection,
  Connections,
  Directory,
  DirectoryChange,
  DirectoryRun,
  Module,
  Role,
  Store,
  UseStore,
} from "./source";

// The parts of docs/openapi.json that the screens use.
export type User = {
  id: string;
  displayName: string;
  role: "requester" | "agent" | "admin";
  /** Someone else knows the password. Nothing else works before it is changed. */
  mustChangePassword: boolean;
};
type Session = {
  user: User | null;
  sessionId: string | null;
  expiresAt: string | null;
  fromMicrosoft: boolean;
  microsoft: "off" | "on" | "test";
  csrfToken: string;
};
/** One sign-in. A page belongs to exactly one, and another one gets a new page. */
export type SignedIn = {
  user: User;
  id: string;
  expires: number;
  /** Microsoft vouched for this person and has to confirm it from time to time. */
  microsoft: boolean;
};
type UserDto = {
  id: string;
  username: string;
  displayName: string;
  role: User["role"];
  disabled: boolean;
  source: "local" | "directory" | "entraId";
  canSignIn: boolean;
  directoryBlocked: boolean;
  version: number;
  createdAt: string;
};
type RunDto = {
  id: string;
  finishedAt: string;
  trial: boolean;
  outcome: DirectoryRun["outcome"];
  errorCode: string | null;
  found: number;
  active: number;
  changes: number;
  conflicts: number;
  losses: number;
  newAgents: number;
  approvedBy: string | null;
};
type DirectoryDto = {
  lastGoodRunAt: string | null;
  expiresAt: string | null;
  active: number;
  canSignIn: boolean;
  runs: RunDto[];
  waiting: RunDto | null;
};
type Person = { id: string; displayName: string; username?: string };
type Summary = {
  id: string;
  number: string;
  subject: string;
  requester: Person;
  assignee: Person | null;
  state: string;
  priority: string;
  type: string;
  category: string;
  source: string;
  createdAt: string;
  updatedAt: string;
};
type Reference = {
  integration: string;
  reference: string;
  assetReference: string | null;
  lastObservedAt: string;
};
type ModuleDto = {
  type: string;
  name: string;
  enabled: boolean;
  configured: boolean;
  limitReachedAt: string | null;
  eventsAllowed: boolean;
};
type ConnectionDto = {
  id: string;
  name: string;
  enabled: boolean;
  version: number;
  keyCreatedAt: string;
  lastEventAt: string | null;
  limitReachedAt: string | null;
};
type DetailDto = {
  summary: Summary;
  description: string;
  staff: {
    version: number;
    allowedStates: string[];
    deviceReference: string | null;
    references: Reference[];
  } | null;
};
type EventDto = {
  id: string;
  at: string;
  actor: string;
  kind: string;
  internal: boolean;
  body: string | null;
  oldValue: string | null;
  newValue: string | null;
};
type Counts = Record<
  "all" | "mine" | "open" | "unassigned" | "urgent" | "waiting" | "resolved",
  number
>;

export class ApiError extends Error {
  constructor(
    public status: number,
    public code: string,
    message: string,
  ) {
    super(message);
  }
}

/** Talks to the server that delivered this page. The session itself is in a cookie that scripts cannot read. */
export const client = {
  current: null as SignedIn | null,
  token: "",
  microsoft: "off" as Session["microsoft"],
  /** Shown by the next page, because a new sign-in replaces the current one. */
  notice: "",
  /** ID of a ticket that was named in the address. Waits for the sign-in and is used once. */
  linked: "",
  /** Null: nobody is signed in. Undefined: not known at the moment, so nothing may be shown. */
  changed: (_next: SignedIn | null | undefined, _problem?: string) => {},
  /** The other tabs share the cookie, so they have to hear about a sign-in or sign-out. */
  tabs: undefined as BroadcastChannel | undefined,
  asking: undefined as Promise<void> | undefined,
  outdated: false,

  accept({ user, sessionId, csrfToken, ...answer }: Session) {
    this.token = csrfToken;
    this.microsoft = answer.microsoft;
    const next =
      user && sessionId
        ? {
            user,
            id: sessionId,
            expires: Date.parse(answer.expiresAt!),
            microsoft: answer.fromMicrosoft,
          }
        : null;
    if (next && this.current?.id === next.id) {
      // The same sign-in, perhaps extended. Everything on the page stays.
      if (
        next.user.displayName !== this.current.user.displayName ||
        next.expires !== this.current.expires
      )
        this.changed((this.current = next));
      return;
    }
    this.current = next;
    this.changed(this.current);
  },
  /** Takes everything off the screen until it is clear who is signed in. */
  leave() {
    this.current = null;
    this.changed(undefined);
  },
  /**
   * Asks the server who is signed in. Only one question at a time. After a change, the answer or failure of an earlier
   * question is dropped and the question repeated, so nothing late can bring back an earlier person. Without a known
   * change, everyone waits for the same answer.
   */
  session(changed = false): Promise<void> {
    this.outdated ||= changed && !!this.asking;
    return (this.asking ??= (async () => {
      try {
        for (;;) {
          this.outdated = false;
          try {
            const answer = await this.send<Session>(
              "GET",
              "/session",
              undefined,
              AbortSignal.timeout(10000),
            );
            if (!this.outdated) return this.accept(answer);
          } catch (e) {
            if (this.outdated) continue;
            // Not known who is signed in: the sign-in form is the safe thing to show.
            if (!this.current) this.changed(null, (e as Error).message);
            throw e;
          }
        }
      } finally {
        this.asking = undefined;
      }
    })());
  },
  /**
   * The cookie has changed. Clears this page and tells the other tabs before anything else can fail. Who is signed in now
   * is read from the cookie, not from the order of the answers.
   */
  async mutated(id?: string) {
    this.leave();
    this.tabs?.postMessage(id);
    await this.session(true);
  },
  async send<T>(
    method: string,
    path: string,
    body?: unknown,
    signal?: AbortSignal,
    // The sign-in this page belongs to. The server refuses the request if the cookie is from another one by now.
    owner?: string,
    retry = true,
  ): Promise<T> {
    let response: Response;
    try {
      response = await fetch("/api/v1" + path, {
        method,
        signal,
        credentials: "same-origin",
        headers: {
          ...(body !== undefined && { "Content-Type": "application/json" }),
          ...(method !== "GET" && { "X-CSRF-Token": this.token }),
          ...(owner && { "X-Expected-Session": owner }),
        },
        body: body === undefined ? undefined : JSON.stringify(body),
      });
    } catch (e) {
      if (signal?.aborted && signal.reason?.name !== "TimeoutError") throw e;
      throw new ApiError(0, "offline", "The server cannot be reached.");
    }
    if (response.ok)
      return (response.status === 204 ? undefined : await response.json()) as T;
    const { code = "error", detail = "" } = await response
      .json()
      .catch(() => ({}));
    if (code === "csrf_invalid" && retry) {
      await this.session(true);
      // Only for the same sign-in. Otherwise the change would be made in someone else's name.
      if (this.current?.id === owner)
        return this.send<T>(method, path, body, signal, owner, false);
    }
    if (code === "session_changed" || code === "unauthenticated") {
      const news = !!owner && this.current?.id === owner;
      if (news) this.leave();
      await this.session(news);
    }
    throw new ApiError(
      response.status,
      code,
      detail ||
        (response.status === 429
          ? "Too many requests. Wait a minute and try again."
          : response.status === 400
            ? "Some of the input is not valid."
            : "Something went wrong. Try again."),
    );
  },
  /**
   * Sends something that gives this browser a new sign-in. If the answer gets lost on the way, the cookie may have
   * changed all the same, so that is checked as well.
   */
  async renew(path: string, body: unknown, owner?: string) {
    let made: Session;
    try {
      made = await this.send<Session>("POST", path, body, undefined, owner);
    } catch (e) {
      if (!(e instanceof ApiError) || e.status === 0) await this.mutated();
      throw e;
    }
    await this.mutated(made.sessionId!);
  },
  async signIn(username: string, password: string) {
    await this.renew("/session", { username, password });
  },
  /** Ends all sessions of this person and starts a new one here. */
  async changePassword(
    currentPassword: string,
    newPassword: string,
    owner: string,
  ) {
    this.notice =
      "Your password is changed. You are signed out everywhere else.";
    try {
      await this.renew(
        "/session/password",
        { currentPassword, newPassword },
        owner,
      );
    } catch (e) {
      this.notice = "";
      throw e;
    }
  },
  async signOut(owner: string) {
    try {
      await this.send("DELETE", "/session", undefined, undefined, owner);
    } catch (e) {
      // Without an answer the session may be over all the same.
      if (!(e instanceof ApiError) || e.status === 0) await this.mutated();
      throw e;
    }
    await this.mutated();
  },
};

/** "inProgress" on the wire, "In progress" on screen. */
export const label = (wire: string) =>
  (wire[0].toUpperCase() + wire.slice(1)).replace(
    /(?!^)[A-Z]/g,
    (c) => " " + c.toLowerCase(),
  );
export const wire = (text: string) =>
  (text[0].toLowerCase() + text.slice(1)).replace(/ (.)/g, (_, c) =>
    c.toUpperCase(),
  );

const roles: Record<User["role"], Role> = {
  requester: "Requester",
  agent: "Agent",
  admin: "Administrator",
};
const wireRole = (role: Role) =>
  (Object.keys(roles) as User["role"][]).find((r) => roles[r] === role)!;

const nobody = owners[0];
const value = (kind: string, text: string | null) =>
  text === null
    ? kind === "assigneeChanged"
      ? nobody
      : "none"
    : kind === "assigneeChanged" || kind === "deviceReferenceChanged"
      ? text
      : label(text);
const changes: Record<string, string> = {
  stateChanged: "Status",
  assigneeChanged: "Assignee",
  priorityChanged: "Priority",
  deviceReferenceChanged: "Device reference",
};
const entry = (e: EventDto): Entry => ({
  kind: changes[e.kind] ? "Activity" : label(e.kind),
  text: changes[e.kind]
    ? `${changes[e.kind]} changed from ${value(e.kind, e.oldValue)} to ${value(e.kind, e.newValue)}`
    : e.kind === "created"
      ? "Ticket created via " + value(e.kind, e.newValue)
      : (e.body ?? ""),
  time: Date.parse(e.at),
  by: e.actor,
  internal: e.internal,
});
const row = (t: Summary): Ticket => ({
  id: t.number,
  subject: t.subject,
  description: "",
  requester: t.requester.displayName,
  owner: t.assignee?.displayName ?? nobody,
  state: label(t.state),
  priority: label(t.priority),
  type: label(t.type),
  category: label(t.category),
  source: label(t.source),
  history: [{ kind: "", text: "", time: Date.parse(t.updatedAt) }],
});

const views: Record<string, [keyof Counts, string]> = {
  "All tickets": ["all", ""],
  "My queue": ["mine", "active=true&assignee=me"],
  Open: ["open", "state=open"],
  Unassigned: ["unassigned", "active=true&assignee=none"],
  Urgent: ["urgent", "active=true&priority=urgent"],
  Waiting: ["waiting", "state=waiting"],
  Resolved: ["resolved", "state=resolved"],
};
const size = 50;
const time = (text: string | null) => (text ? Date.parse(text) : undefined);
const none: Ticket[] = [];

export const useApi: UseStore = (query, open) => {
  const { page, q, filter, sort, pages } = query;
  // Fixed for the life of this page. Another sign-in gets a new page with nothing left of this one.
  const [{ user, id: owner, microsoft }] = useState(() => client.current!);
  const staff = user.role !== "requester";
  // Screens know a ticket by its number, the server by its ID.
  const ids = useRef(new Map<string, string>()).current;
  const people = useRef(new Map<string, string>()).current;
  const requesters = useRef(new Map<string, string>()).current;
  const [list, setList] = useState<{
    for: string;
    view: string;
    items: Ticket[];
    total: number;
  }>();
  const [counts, setCounts] = useState<Counts>();
  const [activity, setActivity] = useState<Activity[]>([]);
  const [agents, setAgents] = useState<string[]>([nobody]);
  const [modules, setModules] = useState<Module[]>([]);
  const [linked, setLinked] = useState<string>();
  const [detail, setDetail] = useState<{ ticket: Ticket; version: number }>();
  const [more, setMore] = useState(false);
  const [timeline, setTimeline] = useState({ of: "", pages: 1 });
  const [sample, setSample] = useState(false);
  const [problem, setProblem] = useState("");
  const [notice, setNotice] = useState(client.notice);
  useEffect(() => void (client.notice = ""), []);
  const [warning, setWarning] = useState("");
  const [crew, setCrew] = useState(0);
  const [revision, setRevision] = useState(0);
  const refresh = useCallback(() => setRevision((x) => x + 1), []);
  const fail = useCallback((e: unknown) => {
    if (e instanceof ApiError) setProblem(e.message);
    else if (!(e instanceof DOMException)) throw e;
  }, []);
  const get = <T>(path: string, signal?: AbortSignal) =>
    client.send<T>("GET", path, undefined, signal, owner);
  const post = <T>(method: string, path: string, body: unknown) =>
    client.send<T>(method, path, body, undefined, owner);

  // Other people work on the same tickets, so look again now and then and when the tab comes back.
  useEffect(() => {
    const look = () => document.visibilityState === "visible" && refresh();
    const timer = setInterval(look, 30000);
    document.addEventListener("visibilitychange", look);
    return () => {
      clearInterval(timer);
      document.removeEventListener("visibilitychange", look);
    };
  }, [refresh]);

  useEffect(() => {
    const stop = new AbortController();
    get<{ demoData: boolean }>("/meta", stop.signal).then(
      (m) => setSample(m.demoData),
      fail,
    );
    if (staff) {
      get<Person[]>("/people/assignable", stop.signal).then((all) => {
        const names = all.map((p) => p.displayName);
        people.clear();
        for (const p of all)
          people.set(
            names.indexOf(p.displayName) === names.lastIndexOf(p.displayName)
              ? p.displayName
              : `${p.displayName} (${p.username})`,
            p.id,
          );
        setAgents([nobody, ...people.keys()]);
      }, fail);
    }
    return () => stop.abort();
  }, [staff, crew]);

  // Again and again, because everyone should notice when messages have to wait.
  useEffect(() => {
    if (!staff) return;
    const stop = new AbortController();
    get<ModuleDto[]>("/integrations", stop.signal).then(
      (all) =>
        setModules(all.map((m) => ({ ...m, limited: time(m.limitReachedAt) }))),
      fail,
    );
    return () => stop.abort();
  }, [staff, revision]);

  useEffect(() => {
    const id = client.linked;
    client.linked = "";
    if (!/^[0-9a-f-]{36}$/i.test(id)) return;
    const stop = new AbortController();
    get<DetailDto>(`/tickets/${id}`, stop.signal).then((d) => {
      ids.set(d.summary.number, d.summary.id);
      setLinked(d.summary.number);
    }, fail);
    return () => stop.abort();
  }, []);

  useEffect(() => {
    if (user.role !== "admin") return;
    const stop = new AbortController();
    const look = () =>
      get<{ expiresAt: string | null; renewalFailed: boolean }>(
        "/certificate",
        stop.signal,
      ).then((c) => {
        const end = Date.parse(c.expiresAt ?? "");
        const until = new Date(end).toLocaleDateString("en-GB", {
          dateStyle: "long",
        });
        setWarning(
          c.renewalFailed
            ? `The new certificate of this server cannot be used. The current one ends on ${until}. The server log says why.`
            : end - Date.now() < 30 * 86400000
              ? `The certificate of this server ends on ${until}. Renew it before that, or nobody can sign in.`
              : "",
        );
      }, fail);
    void look();
    const timer = setInterval(look, 3600000);
    return () => {
      clearInterval(timer);
      stop.abort();
    };
  }, []);

  const overview = page === "Overview";
  useEffect(() => {
    const stop = new AbortController();
    get<Counts>("/tickets/counts", stop.signal).then(setCounts, fail);
    if (overview)
      get<
        {
          ticketId: string;
          ticketNumber: string;
          subject: string;
          entry: EventDto;
        }[]
      >("/activity", stop.signal).then(
        (all) =>
          setActivity(
            all.map((a) => {
              ids.set(a.ticketNumber, a.ticketId);
              return {
                ...entry(a.entry),
                id: a.ticketNumber,
                subject: a.subject,
              };
            }),
          ),
        fail,
      );
    return () => stop.abort();
  }, [overview, revision]);

  // A filter chosen by hand wins over the one of the view, but both must hold for the same field.
  const params = new URLSearchParams(views[page]?.[1]);
  const wanted: [string, string][] = [
    ["state", filter.Status && wire(filter.Status)],
    ["priority", filter.Priority && wire(filter.Priority)],
    ["type", filter.Type && wire(filter.Type)],
    [
      "assignee",
      filter.Assignee &&
        (filter.Assignee === nobody
          ? "none"
          : (people.get(filter.Assignee) ?? "")),
    ],
  ];
  let impossible = false;
  for (const [key, v] of wanted) {
    if (!v) continue;
    const fixed = params.get(key)?.replace(/^me$/, user.id);
    impossible ||= fixed !== undefined && fixed !== v;
    params.set(key, v);
  }
  params.set("sort", wire(sort));
  const view = page + params;
  if (q.trim()) params.set("q", q.trim().slice(0, 120));
  const search = impossible || !views[page] ? "" : params.toString();

  useEffect(() => {
    if (!search) return;
    const stop = new AbortController();
    const timer = setTimeout(
      () =>
        Promise.all(
          Array.from({ length: pages }, (_, i) =>
            get<{ items: Summary[]; total: number }>(
              `/tickets?${search}&page=${i + 1}&pageSize=${size}`,
              stop.signal,
            ),
          ),
        ).then((parts) => {
          if (stop.signal.aborted) return;
          // A ticket can move between pages while they are loaded.
          const unique = new Map(
            parts.flatMap((p) => p.items).map((t) => [t.number, t]),
          );
          unique.forEach((t) => ids.set(t.number, t.id));
          setList({
            for: search,
            view,
            items: [...unique.values()].map(row),
            total: parts[0].total,
          });
        }, fail),
      list?.view === view && list.for !== search ? 150 : 0, // Wait for the next key while typing.
    );
    return () => {
      clearTimeout(timer);
      stop.abort();
    };
  }, [search, view, pages, revision]);

  const depth = timeline.of === open ? timeline.pages : 1;
  useEffect(() => {
    const id = ids.get(open);
    if (!id) return;
    const stop = new AbortController();
    (async () => {
      const [d, first] = await Promise.all([
        get<DetailDto>(`/tickets/${id}`, stop.signal).catch((e: unknown) => {
          // No longer visible to this person, so it must not stay on the screen either.
          if (e instanceof ApiError && e.status === 404 && !stop.signal.aborted)
            setDetail(undefined);
          throw e;
        }),
        get<{ items: EventDto[]; hasMore: boolean }>(
          `/tickets/${id}/events`,
          stop.signal,
        ),
      ]);
      let [events, next] = [first.items, first.hasMore];
      for (let i = 1; i < depth && next; i++) {
        const part = await get<typeof first>(
          `/tickets/${id}/events?before=${events[events.length - 1].id}`,
          stop.signal,
        );
        [events, next] = [[...events, ...part.items], part.hasMore];
      }
      if (stop.signal.aborted) return;
      setMore(next);
      setDetail({
        version: d.staff?.version ?? 0,
        ticket: {
          ...row(d.summary),
          description: d.description,
          history: events.map(entry),
          next: d.staff?.allowedStates.map(label),
          links: d.staff
            ? [
                ...(d.staff.deviceReference ? [d.staff.deviceReference] : []),
                ...d.staff.references.map((r) =>
                  [
                    "From " + r.integration,
                    r.reference,
                    r.assetReference,
                    "last observed " +
                      new Date(r.lastObservedAt).toLocaleString(),
                  ]
                    .filter(Boolean)
                    .join(" · "),
                ),
              ]
            : [],
        },
      });
    })().catch((e: unknown) => stop.signal.aborted || fail(e));
    return () => stop.abort();
  }, [open, depth, revision]);

  /** Shows what went wrong and passes it on, so that forms keep their text. */
  async function write(action: Promise<unknown>) {
    setProblem("");
    try {
      await action;
    } catch (e) {
      fail(e);
      throw e;
    } finally {
      refresh(); // After a conflict this brings in the other person's change.
    }
  }

  /** People can be chosen for tickets, so those lists change along with the accounts. */
  const manage = async (action: Promise<unknown>) => {
    await action;
    setCrew((x) => x + 1);
  };
  const accounts = {
    self: user.id,
    list: async (text: string, pages: number, signal: AbortSignal) => {
      const parts = await Promise.all(
        Array.from({ length: pages }, (_, i) =>
          get<{ items: UserDto[]; total: number }>(
            `/users?page=${i + 1}&pageSize=${size}&q=${encodeURIComponent(text.trim().slice(0, 120))}`,
            signal,
          ),
        ),
      );
      const items = parts
        .flatMap((p) => p.items)
        .map((u): Account => ({
          id: u.id,
          username: u.username,
          name: u.displayName,
          role: roles[u.role],
          from: ({ directory: "Directory", entraId: "Microsoft" } as const)[
            u.source as "directory"
          ],
          canSignIn: u.canSignIn,
          blockedThere: u.directoryBlocked,
          disabled: u.disabled,
          version: u.version,
          created: Date.parse(u.createdAt),
        }));
      return { items, total: parts[0].total };
    },
    create: (
      a: Pick<Account, "username" | "name" | "role">,
      password: string,
    ) =>
      manage(
        post("POST", "/users", {
          username: a.username,
          displayName: a.name,
          role: wireRole(a.role),
          password,
        }),
      ),
    update: (
      { id, version }: Account,
      c: Partial<Pick<Account, "name" | "role" | "disabled">>,
    ) =>
      manage(
        post("PATCH", `/users/${id}`, {
          version,
          displayName: c.name,
          role: c.role && wireRole(c.role),
          disabled: c.disabled,
        }).then(() => (id === user.id ? client.session() : undefined)),
      ),
    reset: ({ id, version }: Account, password: string) =>
      post("POST", `/users/${id}/password`, { version, password }),
    directory: async (signal: AbortSignal): Promise<Directory> => {
      const d = await get<DirectoryDto>("/directory", signal);
      const run = (r: RunDto): DirectoryRun => ({
        ...r,
        time: Date.parse(r.finishedAt),
        error: r.errorCode ?? undefined,
        approvedBy: r.approvedBy ?? undefined,
      });
      return {
        good: d.lastGoodRunAt ? Date.parse(d.lastGoodRunAt) : undefined,
        expires: d.expiresAt ? Date.parse(d.expiresAt) : undefined,
        active: d.active,
        canSignIn: d.canSignIn,
        runs: d.runs.map(run),
        waiting: d.waiting ? run(d.waiting) : undefined,
      };
    },
    directoryChanges: (run: string, page: number, signal: AbortSignal) =>
      get<{ items: DirectoryChange[]; total: number }>(
        `/directory/runs/${run}/changes?page=${page}&pageSize=${size}`,
        signal,
      ),
    approve: (run: string) =>
      post("POST", `/directory/runs/${run}/approve`, undefined),
  };

  const connection = (c: ConnectionDto): Connection => ({
    ...c,
    keyCreated: Date.parse(c.keyCreatedAt),
    last: time(c.lastEventAt),
    limited: time(c.limitReachedAt),
  });
  /** The list of products shows the same, on every page. */
  const changed = <T>(action: Promise<T>) => action.finally(refresh);
  const connections: Connections = {
    list: (signal) =>
      get<ConnectionDto[]>("/connections", signal).then((all) =>
        all.map(connection),
      ),
    create: (name) =>
      changed(
        post<{ key: string }>("POST", "/connections", {
          type: "monitor",
          name,
        }),
      ).then((made) => made.key),
    renew: ({ id, version }) =>
      changed(
        post<{ key: string }>("POST", `/connections/${id}/key`, { version }),
      ).then((made) => made.key),
    turn: ({ id, version }, enabled) =>
      changed(post("PATCH", `/connections/${id}`, { version, enabled })),
    retire: ({ id, version }) =>
      changed(
        post("DELETE", `/connections/${id}?version=${version}`, undefined),
      ),
  };
  // Whoever has to wait is asked to come back within an hour, so after that it is over or this time is newer.
  const flooded = modules
    .filter(
      (m) =>
        m.eventsAllowed &&
        m.enabled &&
        m.limited &&
        Date.now() - m.limited < 3600000,
    )
    .map(
      (m) =>
        `${m.name} has made too many new tickets within an hour. More outages are waiting there and come in later.`,
    );

  // While typing, the previous rows stay until the new ones arrive. Rows of another view or filter would be misleading.
  const shown = search && list?.view === view ? list : undefined;
  const store: Store = {
    api: true,
    staff,
    me: client.current?.user.displayName ?? user.displayName,
    role: roles[user.role],
    label: sample ? "Lab prototype · Sample data" : "Lab prototype",
    owners: agents,
    results: shown?.items ?? none,
    total: shown?.total ?? 0,
    loading: !!search && shown?.for !== search,
    problem,
    dismiss: () => setProblem(""),
    count: (view) => counts?.[views[view][0]] ?? 0,
    activity,
    ticket: open && detail?.ticket.id === open ? detail.ticket : undefined,
    linked,
    modules,
    connections: user.role === "admin" ? connections : undefined,
    requesters: staff
      ? async (text) => {
          const name = text.replace(/ \([^)]*\)$/, "");
          const found = await get<Person[]>(
            "/people/requesters?q=" + encodeURIComponent(name.slice(0, 120)),
          );
          const names = found.map((p) => `${p.displayName} (${p.username})`);
          found.forEach((p, i) => requesters.set(names[i], p.id));
          return names;
        }
      : undefined,
    create: async (d: Draft) => {
      const requesterId = requesters.get(d.requester);
      if (staff && !requesterId)
        throw new ApiError(0, "requester", "Choose a requester from the list.");
      const made = await post<DetailDto>("POST", "/tickets", {
        subject: d.subject,
        description: d.description,
        type: wire(d.type),
        category: wire(d.category),
        ...(staff && {
          requesterId,
          priority: wire(d.priority),
          assigneeId: people.get(d.owner),
        }),
      });
      ids.set(made.summary.number, made.summary.id);
      refresh();
    },
    change: (t, key, v) =>
      write(
        post("PATCH", `/tickets/${ids.get(t.id)}`, {
          version: detail?.version,
          ...(key !== "owner"
            ? { [key]: wire(v) }
            : v === nobody
              ? { unassign: true }
              : { assigneeId: people.get(v) }),
        }),
      ),
    comment: (t, body, internal) =>
      write(
        post("POST", `/tickets/${ids.get(t.id)}/comments`, {
          body,
          internal,
        }),
      ),
    older: more ? () => setTimeline({ of: open, pages: depth + 1 }) : undefined,
    signOut: () =>
      void client.signOut(owner).catch((e) => {
        fail(e);
        // The message is at the top, and the button is in sight also when the page was scrolled.
        window.scrollTo(0, 0);
      }),
    // Whoever comes from Microsoft has no password here.
    changePassword: microsoft
      ? undefined
      : (current, next) => client.changePassword(current, next, owner),
    ends: microsoft ? client.current?.expires : undefined,
    // In a window of its own, so that text on this page is not lost.
    extend: () => {
      if (
        !window.open(
          "/signin/microsoft?extend=true",
          "_blank",
          "popup,width=520,height=680",
        )
      )
        setProblem(
          "Your browser blocked the small window. Allow it and try again.",
        );
    },
    notice,
    warning: [warning, ...flooded].filter(Boolean).join(" "),
    tell: setNotice,
    accounts: user.role === "admin" ? accounts : undefined,
  };
  return store;
};
