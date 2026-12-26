import { useEffect, useRef, useState } from "react";
import { createRoot } from "react-dom/client";
import "./style.css";
import {
  priorities,
  states,
  types,
  initialLinks,
  type Ticket,
  type Links,
} from "./model";
import type { UseStore } from "./source";
import { useDemo } from "./demo";
import { useApi } from "./api";
import { extended, Extended, SignIn } from "./SignIn";
import {
  Avatar,
  BrandWordmark,
  Ending,
  Lockup,
  Message,
  Status,
  Priority,
  Select,
  Table,
  age,
} from "./ui";
import { AppIcon, Icon, otherApps, type IconName } from "./icons";
import { Create, Detail } from "./forms";
import { Accounts, ChangePassword } from "./Accounts";
import { Integrations } from "./Integrations";

const views: Record<string, IconName> = {
  "All tickets": "ticket",
  "My queue": "inbox",
  Open: "open",
  Unassigned: "user",
  Urgent: "urgent",
  Waiting: "clock",
  Resolved: "done",
};
const quick = ["Open", "Unassigned", "Urgent", "Waiting", "Resolved"];
const empty = { Status: "", Assignee: "", Priority: "", Type: "" };
function App({ useStore }: { useStore: UseStore }) {
  const [page, go] = useState("All tickets"),
    [id, pick] = useState(""),
    [links, connect] = useState(initialLinks),
    [creating, create] = useState(false),
    [password, choose] = useState(false),
    [menu, toggle] = useState(false);
  const [q, query] = useState(""),
    [filter, apply] = useState(empty),
    [sort, order] = useState("Updated"),
    [pages, extend] = useState(1);
  const store = useStore({ page, q, filter, sort, pages }, id);
  const { api, staff, results, total, ticket: t, linked } = store;
  useEffect(() => {
    if (linked) pick(linked);
  }, [linked]);
  const filters = {
    Status: states,
    ...(staff && { Assignee: store.owners }),
    Priority: priorities,
    Type: types,
  };
  const quicks = staff
    ? quick
    : quick.filter((n) => n !== "Unassigned" && n !== "Urgent");
  /** Requesters only ever have their own tickets. */
  const title = (name: string) =>
    !staff && name === "All tickets" ? "My requests" : name;
  const [, tick] = useState(0);
  useEffect(() => {
    const timer = setInterval(() => tick((x) => x + 1), 60000);
    return () => clearInterval(timer);
  }, []);
  // The other apps are only shown. A click says so, because there is nothing to open.
  const [said, say] = useState("");
  useEffect(() => {
    if (!said) return;
    const timer = setTimeout(() => say(""), 6000);
    return () => clearTimeout(timer);
  }, [said]);
  const heading = useRef<HTMLElement>(null),
    menuButton = useRef<HTMLButtonElement>(null),
    opener = useRef<HTMLElement>(null),
    search = useRef<HTMLInputElement>(null);
  const queue = views[page] && !id;
  useEffect(() => extend(1), [page, q, filter, sort]);
  useEffect(() => {
    heading.current?.focus();
    window.scrollTo(0, 0);
  }, [id, page]);
  useEffect(() => {
    function key(e: KeyboardEvent) {
      // Dialogs handle their own keys, and "/" may be part of a password.
      if (document.querySelector("dialog[open]")) return;
      if (e.key === "Escape") {
        if (menu) closeMenu();
        else pick("");
      }
      if (e.key === "/" && queue && document.activeElement !== search.current) {
        e.preventDefault();
        search.current?.focus();
      }
    }
    window.addEventListener("keydown", key);
    return () => window.removeEventListener("keydown", key);
  }, [queue, menu]);
  useEffect(() => {
    if (menu)
      document.querySelector<HTMLButtonElement>("aside nav button")?.focus();
  }, [menu]);
  useEffect(() => {
    // The menu covers the page only in narrower windows. A wider one must not leave the page blocked.
    const wide = matchMedia("(min-width: 1181px)");
    const close = () => {
      toggle(false);
      // If the focus was on a button that only narrower windows have, it is lost.
      requestAnimationFrame(() => {
        const now = document.activeElement;
        if (!now || now === document.body || !now.checkVisibility())
          heading.current?.focus({ preventScroll: true });
      });
    };
    wide.addEventListener("change", close);
    return () => wide.removeEventListener("change", close);
  }, []);
  function closeMenu() {
    toggle(false);
    // The page is still inert at this moment, so the button takes the focus a frame later.
    requestAnimationFrame(() => menuButton.current?.focus());
  }
  /** Also if the page is already there, for example after a choice in the menu. */
  function focusPage() {
    requestAnimationFrame(() => {
      heading.current?.focus();
      window.scrollTo(0, 0);
    });
  }
  function leaveMenu() {
    toggle(false);
    focusPage();
  }
  /** After a dialog. What opened it may be hidden by now, because the window has another width. */
  function focusOpener() {
    requestAnimationFrame(() =>
      [opener.current, menuButton.current, heading.current]
        .find((x) => x?.checkVisibility())
        ?.focus({ preventScroll: true }),
    );
  }
  function clear() {
    query("");
    apply(empty);
    order("Updated");
  }
  function navigate(name: string) {
    go(name);
    pick("");
    clear();
    if (menu) leaveMenu();
    store.tell?.("");
  }
  function nav(name: string, icon?: IconName) {
    return (
      <button
        key={name}
        title={title(name)}
        aria-current={page === name ? "page" : undefined}
        onClick={() => navigate(name)}
      >
        <Icon name={icon ?? views[name]} />
        <span>{title(name)}</span>
        {!icon && <small>{store.count(name)}</small>}
      </button>
    );
  }
  return (
    <>
      <aside className={menu ? "visible" : ""}>
        <div className="brand">
          <BrandWordmark />
          <picture className="brand-bear">
            <source
              media="(forced-colors: active) and (prefers-color-scheme: light)"
              srcSet="/brand/bear-navy.svg"
            />
            <img src="/brand/bear.svg" alt="BearFrame" />
          </picture>
          <button
            className="quiet icon-only mobile"
            aria-label="Close menu"
            onClick={closeMenu}
          >
            <Icon name="close" />
          </button>
        </div>
        <div className="app">
          <AppIcon name="Tickets" />
          <span>Tickets</span>
        </div>
        <nav>
          <h3>Workspace</h3>
          {nav("Overview", "grid")}
          {nav("All tickets")}
          {staff && nav("My queue")}
          <h3>Quick views</h3>
          {quicks.map((n) => nav(n))}
        </nav>
        <div className="bottom">
          {store.accounts && nav("Accounts", "users")}
          {staff && nav("Integrations", "plug")}
          {store.signOut && (
            <div className="pair">
              {store.changePassword && (
                <button
                  aria-label="Change password"
                  title="Change password"
                  onClick={(e) => {
                    opener.current = menu
                      ? menuButton.current
                      : e.currentTarget;
                    toggle(false);
                    choose(true);
                  }}
                >
                  <Icon name="key" />
                  <span>Password</span>
                </button>
              )}
              <button
                title="Sign out"
                onClick={() => {
                  // If it fails, the message is on the page.
                  if (menu) leaveMenu();
                  store.signOut!();
                }}
              >
                <Icon name="out" />
                <span>Sign out</span>
              </button>
            </div>
          )}
          <div className="profile" title={`${store.me}, ${store.role}`}>
            <Avatar name={store.me} />
            <div>
              {store.me}
              <small>{store.role}</small>
            </div>
          </div>
          <div className="apps" role="group" aria-label="Other BearFrame apps">
            {otherApps.map((name) => (
              <button
                key={name}
                title={name}
                onClick={() =>
                  say(
                    `${name} is a separate app. This one has no link to it, so nothing was opened.`,
                  )
                }
              >
                <AppIcon name={name} />
                <span>{name}</span>
              </button>
            ))}
          </div>
          <small className="version">Version {__VERSION__}</small>
        </div>
        {menu && <Notice text={said} />}
      </aside>
      {menu && <div className="shade" aria-hidden="true" onClick={closeMenu} />}
      <main inert={menu} ref={heading} tabIndex={-1}>
        <header className="bar">
          <button
            ref={menuButton}
            className="quiet icon-only mobile"
            aria-label="Menu"
            aria-expanded={menu}
            onClick={() => toggle(!menu)}
          >
            <Icon name="menu" />
          </button>
          <Lockup />
          <span className="crumb">
            Workspace
            <Icon name="arrow" />
            <b>{title(page)}</b>
          </span>
          <span className="demo">
            <Icon name="flask" />
            {store.label}
          </span>
        </header>
        <Ending ends={store.ends} extend={store.extend} />
        {store.warning && <Message kind="warning">{store.warning}</Message>}
        {store.problem && (
          <Message kind="error" close={store.dismiss}>
            {store.problem}
          </Message>
        )}
        {store.notice && (
          <Message kind="done" close={() => store.tell?.("")}>
            {store.notice}
          </Message>
        )}
        {page === "Accounts" && store.accounts ? (
          <Accounts api={store.accounts} tell={store.tell!} />
        ) : id ? (
          <>
            <button className="back" onClick={() => pick("")}>
              <Icon name="back" />
              Back to {title(page)}
            </button>
            {t && <Detail key={t.id} t={t} links={links} store={store} />}
          </>
        ) : (
          <>
            <div className="title">
              <h1>
                {title(page)}
                {queue && <small className="count">{total}</small>}
              </h1>
              <button
                className="primary"
                onClick={(e) => {
                  opener.current = e.currentTarget;
                  create(true);
                }}
              >
                <Icon name="plus" />
                New ticket
              </button>
            </div>
            {queue ? (
              <div className="panel">
                <div className="toolbar">
                  <div className="search">
                    <Icon name="search" />
                    <input
                      type="search"
                      aria-label="Search tickets"
                      ref={search}
                      value={q}
                      placeholder="Search tickets…"
                      onChange={(e) => query(e.target.value)}
                    />
                    <kbd>/</kbd>
                  </div>
                  {(Object.keys(filters) as (keyof typeof filters)[]).map(
                    (k) => (
                      <Select
                        key={k}
                        label={k}
                        all
                        items={filters[k]!}
                        value={filter[k]}
                        set={(v) => apply({ ...filter, [k]: v })}
                      />
                    ),
                  )}
                  {(q || Object.values(filter).some(Boolean)) && (
                    <button onClick={clear}>
                      <Icon name="close" />
                      Clear filters
                    </button>
                  )}
                  <div className="sort">
                    <Icon name="sort" />
                    <Select
                      label="Sort by"
                      value={sort}
                      items={["Updated", "Newest", "Priority", "Subject"]}
                      set={order}
                    />
                  </div>
                </div>
                <Queue
                  results={results}
                  pick={pick}
                  loading={store.loading && !results.length}
                />
                {results.length < total && (
                  <button className="wide" onClick={() => extend(pages + 1)}>
                    Show more · {results.length} of {total}
                  </button>
                )}
              </div>
            ) : page === "Overview" ? (
              <>
                <div className="panel metrics">
                  {quicks.map((n) => (
                    <button key={n} onClick={() => navigate(n)}>
                      <span className="line">
                        <Icon name={views[n]} />
                        {n}
                      </span>
                      <b>{store.count(n)}</b>
                    </button>
                  ))}
                </div>
                <article className="panel">
                  <h2>Recent activity</h2>
                  {store.activity.map((x, i) => (
                    <button
                      key={i}
                      className="activity"
                      onClick={() => pick(x.id)}
                    >
                      <small>{x.id}</small>
                      <div>
                        {x.subject}
                        <small>
                          {x.kind} · {x.text}
                        </small>
                      </div>
                      <small>{age(x.time)}</small>
                    </button>
                  ))}
                </article>
              </>
            ) : api ? (
              <Integrations
                modules={store.modules}
                api={store.connections}
                tell={store.tell!}
              />
            ) : (
              <Settings
                links={links}
                change={connect}
                simulate={(source) => {
                  const made = store.simulate!(source);
                  navigate("All tickets");
                  pick(made);
                }}
              />
            )}
          </>
        )}
        {password && (
          <ChangePassword
            save={store.changePassword!}
            close={() => {
              choose(false);
              focusOpener();
            }}
          />
        )}
        {creating && (
          <Create
            store={store}
            close={() => {
              create(false);
              focusOpener();
            }}
            save={async (d) => {
              await store.create(d);
              navigate("All tickets");
              create(false);
              focusPage();
            }}
          />
        )}
      </main>
      {!menu && <Notice text={said} />}
    </>
  );
}
/** At the bottom of the window. In the open menu it has its own place below everything else, so it covers nothing. */
function Notice({ text }: { text: string }) {
  const box = useRef<HTMLDivElement>(null);
  useEffect(() => {
    // The menu may be longer than the window.
    if (text) box.current?.scrollIntoView({ block: "nearest" });
  }, [text]);
  return (
    <div ref={box} className="note-bar" role="status">
      {text && <span>{text}</span>}
    </div>
  );
}
function Queue({
  results,
  pick,
  loading,
}: {
  results: Ticket[];
  pick: (id: string) => void;
  loading: boolean;
}) {
  return (
    <Table
      label="Tickets"
      rows={results}
      rowKey={(x) => x.id}
      pick={(x) => pick(x.id)}
      empty={
        loading ? (
          "Loading tickets…"
        ) : (
          <>
            <img
              className="empty-ticket-bear"
              src="/brand/bear-tickets.svg"
              alt=""
            />
            No tickets match this view. Try another queue or clear your filters.
          </>
        )
      }
      columns={[
        { name: "ID", lead: true, cell: (x) => x.id },
        {
          name: "Subject",
          lead: true,
          cell: (x) => (
            <>
              <button>{x.subject}</button>
              <small>{x.requester}</small>
            </>
          ),
        },
        { name: "Status", cell: (x) => <Status value={x.state} /> },
        { name: "Priority", cell: (x) => <Priority value={x.priority} /> },
        {
          name: "Assignee",
          cell: (x) => (
            <span className="line">
              <Avatar name={x.owner} />
              {x.owner}
            </span>
          ),
        },
        {
          name: "Updated",
          cell: (x) => age(x.history[0].time),
          title: (x) => new Date(x.history[0].time).toLocaleString(),
        },
        { name: "Source", cell: (x) => x.source },
      ]}
    />
  );
}
function Settings({
  links,
  change,
  simulate,
}: {
  links: Links;
  change: (l: Links) => void;
  simulate: (s: "Monitor" | "Software Center") => void;
}) {
  return (
    <>
      <p className="panel remark">
        <Icon name="flask" />
        <span>
          Local demo only. All connections are simulated. Refresh to reset
          tickets and settings.
        </span>
      </p>
      {(
        [
          [
            "Endpoint",
            "Show linked device details and Software Center requests.",
          ],
          ["Monitor", "Create one incident for the sample storage alert."],
          ["Remote", "Preview a remote session on a linked Endpoint device."],
        ] as const
      ).map(([name, desc]) => (
        <article key={name} className="panel module">
          <AppIcon name={name} />
          <div>
            <h2>BearFrame {name}</h2>
            <p>{desc}</p>
          </div>
          <button
            role="switch"
            className="quiet switch"
            aria-label={name}
            aria-checked={links[name]}
            onClick={() => change({ ...links, [name]: !links[name] })}
          >
            {links[name] ? "Simulated connection" : "Disconnected"}
            <i />
          </button>
          {links[name] && name !== "Remote" && (
            <div className="actions">
              <button
                onClick={() =>
                  simulate(name === "Endpoint" ? "Software Center" : "Monitor")
                }
              >
                {name === "Endpoint"
                  ? "Simulate app request"
                  : "Simulate alert"}
              </button>
            </div>
          )}
        </article>
      ))}
    </>
  );
}
createRoot(document.getElementById("root")!).render(
  import.meta.env.VITE_DATA_SOURCE === "api" ? (
    extended ? (
      <Extended />
    ) : (
      <SignIn>{(session) => <App key={session.id} useStore={useApi} />}</SignIn>
    )
  ) : (
    <App useStore={useDemo} />
  ),
);
