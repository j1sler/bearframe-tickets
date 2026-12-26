import { useEffect, useRef, useState, type ReactNode } from "react";
import type { Account, Accounts as Api, Role } from "./source";
import { Icon, Mark } from "./icons";
import { age, Avatar, Message, Select, Table } from "./ui";
import { Directory } from "./Directory";

const roles: Role[] = ["Requester", "Agent", "Administrator"];
const rights: Record<Role, string> = {
  Requester: "Creates tickets and sees only their own.",
  Agent: "Sees and works on all tickets, including internal notes.",
  Administrator: "Same as an agent, and manages all accounts.",
};
const access = ["Can sign in", "Cannot sign in"];

/** A dialog with one form. It stays open with everything typed until saving has worked. */
export function Form({
  title,
  action,
  save,
  close,
  final = false,
  children,
}: {
  title: string;
  action: string;
  save: () => Promise<unknown>;
  close: () => void;
  /** Something to read and not to cancel. Only the button at the end closes it. */
  final?: boolean;
  children: ReactNode;
}) {
  const ref = useRef<HTMLDialogElement>(null),
    [problem, report] = useState(""),
    [busy, wait] = useState(false);
  useEffect(() => {
    ref.current?.showModal();
    ref.current?.querySelector<HTMLElement>("input, select")?.focus();
  }, []);
  return (
    <dialog
      ref={ref}
      aria-label={title}
      onCancel={(e) => {
        e.preventDefault();
        if (!busy && !final) close();
      }}
      // Browsers close a dialog on the second Escape in any case.
      onClose={final ? close : undefined}
    >
      <form
        onSubmit={(e) => {
          e.preventDefault();
          if (busy) return;
          wait(true);
          report("");
          save().catch((error: Error) => {
            report(error.message);
            wait(false);
          });
        }}
      >
        <header>
          <h2>{title}</h2>
          {!final && (
            <button
              type="button"
              className="quiet icon-only"
              aria-label="Close"
              disabled={busy}
              onClick={close}
            >
              <Icon name="close" />
            </button>
          )}
        </header>
        {problem && <Message kind="error">{problem}</Message>}
        {children}
        <footer>
          {!final && (
            <button type="button" disabled={busy} onClick={close}>
              Cancel
            </button>
          )}
          <button className="primary" disabled={busy}>
            {action}
          </button>
        </footer>
      </form>
    </dialog>
  );
}

/** 20 characters without look-alikes, about 112 bits. */
function generate() {
  const letters = "abcdefghijkmnpqrstuvwxyzACDEFGHJKLMNPQRTUVWXY34679";
  const picked: string[] = [];
  while (picked.length < 20)
    for (const byte of crypto.getRandomValues(new Uint8Array(32)))
      // Leaving out the uneven rest keeps every letter equally likely.
      if (byte < 256 - (256 % letters.length) && picked.length < 20)
        picked.push(letters[byte % letters.length]);
  return picked.join("").replace(/(.{5})(?=.)/g, "$1-");
}

export function NewPassword({
  label,
  value,
  set,
  forOther = false,
}: {
  label: string;
  value: string;
  set: (v: string) => void;
  forOther?: boolean;
}) {
  const [visible, show] = useState(false);
  return (
    <>
      <label>
        {label}
        <input
          type={visible ? "text" : "password"}
          // Someone else's password has no place in this browser's password store.
          autoComplete={forOther ? "off" : "new-password"}
          data-secret
          spellCheck={false}
          required
          minLength={14}
          maxLength={256}
          value={value}
          onChange={(e) => set(e.target.value)}
        />
      </label>
      <div className="line under">
        <small>At least 14 characters</small>
        {forOther && (
          <button
            type="button"
            onClick={() => {
              set(generate());
              show(true);
            }}
          >
            Generate
          </button>
        )}
        <button type="button" onClick={() => show(!visible)}>
          {visible ? "Hide" : "Show"}
        </button>
      </div>
    </>
  );
}

const pass = (name: string) => (
  <p>
    Give {name} the password in person. It cannot be shown again. They choose
    their own when they sign in.
  </p>
);

export function ChangePassword({
  save,
  close,
}: {
  save: (current: string, next: string) => Promise<unknown>;
  close: () => void;
}) {
  const [current, setCurrent] = useState(""),
    [next, setNext] = useState(""),
    [again, setAgain] = useState("");
  return (
    <Form
      title="Change password"
      action="Change password"
      close={close}
      save={async () => {
        if (next !== again) throw new Error("The new passwords are different.");
        if (next === current) throw new Error("Choose a different password.");
        await save(current, next);
      }}
    >
      <label>
        Current password
        <input
          type="password"
          autoComplete="current-password"
          required
          maxLength={256}
          value={current}
          onChange={(e) => setCurrent(e.target.value)}
        />
      </label>
      <NewPassword label="New password" value={next} set={setNext} />
      <label>
        Repeat new password
        <input
          type="password"
          autoComplete="new-password"
          required
          maxLength={256}
          value={again}
          onChange={(e) => setAgain(e.target.value)}
        />
      </label>
      <p>This signs you out everywhere else.</p>
    </Form>
  );
}

function NewAccount({
  save,
  close,
}: {
  save: (
    a: Pick<Account, "username" | "name" | "role">,
    password: string,
  ) => Promise<unknown>;
  close: () => void;
}) {
  const [name, setName] = useState(""),
    [username, setUsername] = useState(""),
    [typed, touch] = useState(false),
    [role, setRole] = useState<Role>("Requester"),
    [password, setPassword] = useState("");
  /** "Zoë van Dam" becomes "zoe.van.dam", until someone types their own. */
  const suggest = (text: string) =>
    text
      .normalize("NFKD")
      .toLowerCase()
      .replace(/ß/g, "ss")
      .replace(/[^a-z0-9\s._-]/g, "")
      .trim()
      .replace(/\s+/g, ".")
      .slice(0, 64);
  return (
    <Form
      title="New account"
      action="Create account"
      close={close}
      save={() => save({ username, name: name.trim(), role }, password)}
    >
      <label>
        Name
        <input
          required
          maxLength={80}
          autoComplete="off"
          value={name}
          onChange={(e) => {
            setName(e.target.value);
            if (!typed) setUsername(suggest(e.target.value));
          }}
        />
      </label>
      <label>
        Username
        <input
          required
          pattern="[a-z0-9][a-z0-9._\-]{2,63}"
          title="3 to 64 small letters, digits, dots, dashes or underscores. Starts with a letter or digit."
          maxLength={64}
          autoComplete="off"
          autoCapitalize="none"
          spellCheck={false}
          value={username}
          onChange={(e) => {
            touch(true);
            setUsername(e.target.value.toLowerCase());
          }}
        />
      </label>
      <label>
        Role
        <Select
          label="Role"
          items={roles}
          value={role}
          set={(v) => setRole(v as Role)}
        />
      </label>
      <small className="under">{rights[role]}</small>
      <NewPassword
        label="First password"
        value={password}
        set={setPassword}
        forOther
      />
      {password && pass(name.trim() || "them")}
    </Form>
  );
}

function EditAccount({
  account,
  self,
  save,
  reset,
  close,
}: {
  account: Account;
  self: boolean;
  save: (
    changes: Partial<Pick<Account, "name" | "role" | "disabled">>,
  ) => Promise<unknown>;
  reset: () => void;
  close: () => void;
}) {
  const [name, setName] = useState(account.name),
    [role, setRole] = useState(account.role),
    [disabled, disable] = useState(account.disabled);
  const { from } = account;
  const ends = role !== account.role || disabled !== account.disabled;
  return (
    <Form
      title={account.username}
      action="Save"
      close={close}
      // Only what was changed here, so that nothing another administrator did meanwhile is undone.
      save={() =>
        save({
          ...(name.trim() !== account.name && { name: name.trim() }),
          ...(role !== account.role && { role }),
          ...(disabled !== account.disabled && { disabled }),
        })
      }
    >
      <label>
        Name
        <input
          required
          maxLength={80}
          autoComplete="off"
          disabled={!!from}
          value={name}
          onChange={(e) => setName(e.target.value)}
        />
      </label>
      <label>
        Role
        <Select
          label="Role"
          items={roles}
          value={role}
          disabled={self || !!from}
          set={(v) => setRole(v as Role)}
        />
      </label>
      <small className="under">{rights[role]}</small>
      <label>
        Access
        <Select
          label="Access"
          items={access}
          value={access[Number(disabled)]}
          disabled={self}
          set={(v) => disable(v === access[1])}
        />
      </label>
      {self ? (
        <p>Another administrator can change your role and access.</p>
      ) : from ? (
        <p>
          {from === "Directory"
            ? "Name and role come from the directory."
            : "Name and role come from Microsoft and are updated at each sign-in."}
          {!account.canSignIn &&
            " Signing in is not set up for these accounts."}
          {account.blockedThere &&
            (from === "Directory"
              ? " The directory blocks this person as well, and that can only be lifted there."
              : " This person has no role in Microsoft any more, and that can only be changed there.")}
        </p>
      ) : (
        <button type="button" className="wide" onClick={reset}>
          Set a new password…
        </button>
      )}
      {ends && (
        <p role="status">
          Saving signs {account.name} out everywhere.
          {account.role !== "Requester" &&
            (disabled || role === "Requester") &&
            " Tickets stay assigned to them until someone changes that."}
        </p>
      )}
    </Form>
  );
}

function ResetPassword({
  account,
  save,
  close,
}: {
  account: Account;
  save: (password: string) => Promise<unknown>;
  close: () => void;
}) {
  const [password, set] = useState("");
  return (
    <Form
      title={"New password for " + account.name}
      action="Set password"
      close={close}
      save={() => save(password)}
    >
      <NewPassword label="New password" value={password} set={set} forOther />
      {password && pass(account.name)}
      <p>
        This signs {account.name} out everywhere and ends a lock after too many
        wrong passwords.
      </p>
    </Form>
  );
}

/** What an account may do is a decision and not a health status, so there is no color. The empty ring: not set up. */
function Access({ account: a }: { account: Account }) {
  const [icon, text] = a.disabled
    ? (["no", "Cannot sign in"] as const)
    : a.blockedThere
      ? ([
          "no",
          a.from === "Microsoft"
            ? "No role in Microsoft"
            : "Blocked in directory",
        ] as const)
      : !a.canSignIn
        ? ([undefined, "No sign-in yet"] as const)
        : (["done", "Can sign in"] as const);
  return (
    <span className="badge">
      {icon ? <Icon name={icon} /> : <Mark name="off" />}
      {text}
    </span>
  );
}

export function Accounts({
  api,
  tell,
}: {
  api: Api;
  tell: (text: string) => void;
}) {
  const [q, query] = useState(""),
    [pages, extend] = useState(1),
    [revision, refresh] = useState(0),
    [list, set] = useState<{ items: Account[]; total: number }>(),
    [problem, report] = useState(""),
    [directory, open] = useState(false),
    [dialog, show] = useState<{
      kind: "new" | "edit" | "reset";
      account?: Account;
    }>();
  const account = dialog?.account;
  useEffect(() => {
    const stop = new AbortController();
    const timer = setTimeout(
      () =>
        api.list(q, pages, stop.signal).then(
          (found) => {
            if (stop.signal.aborted) return;
            set(found);
            report("");
          },
          (e: Error) => stop.signal.aborted || report(e.message),
        ),
      q ? 150 : 0,
    );
    return () => {
      clearTimeout(timer);
      stop.abort();
    };
  }, [q, pages, revision]);
  const close = () => show(undefined);
  const done = async (action: Promise<unknown>, text: string) => {
    // Also after a failure: the list then shows what someone else changed meanwhile.
    await action.finally(() => refresh((x) => x + 1));
    close();
    tell(text);
  };
  if (directory)
    return <Directory api={api} tell={tell} back={() => open(false)} />;
  return (
    <>
      <div className="title">
        <h1>
          Accounts
          {list && <small className="count">{list.total}</small>}
        </h1>
        <div className="line">
          <button onClick={() => open(true)}>
            <Icon name="tree" />
            Directory
          </button>
          <button className="primary" onClick={() => show({ kind: "new" })}>
            <Icon name="plus" />
            New account
          </button>
        </div>
      </div>
      {problem && <Message kind="error">{problem}</Message>}
      <div className="panel">
        <div className="toolbar">
          <div className="search">
            <Icon name="search" />
            <input
              type="search"
              aria-label="Search accounts"
              placeholder="Search accounts…"
              maxLength={120}
              value={q}
              onChange={(e) => {
                query(e.target.value);
                extend(1);
              }}
            />
          </div>
        </div>
        <Table
          label="Accounts"
          rows={list?.items ?? []}
          rowKey={(a) => a.id}
          pick={(account) => show({ kind: "edit", account })}
          empty={list ? "No account matches this search." : "Loading accounts…"}
          columns={[
            {
              name: "Name",
              lead: true,
              cell: (a) => (
                <span className="line">
                  <Avatar name={a.name} />
                  <span>
                    <button>{a.name}</button>
                    <small>
                      {a.username}
                      {a.id === api.self && " · You"}
                      {a.from && " · " + a.from}
                    </small>
                  </span>
                </span>
              ),
            },
            { name: "Role", cell: (a) => a.role },
            { name: "Access", cell: (a) => <Access account={a} /> },
            {
              name: "Created",
              cell: (a) => age(a.created),
              title: (a) => new Date(a.created).toLocaleString(),
            },
          ]}
        />
        {list && list.items.length < list.total && (
          <button className="wide" onClick={() => extend(pages + 1)}>
            Show more · {list.items.length} of {list.total}
          </button>
        )}
      </div>
      {dialog?.kind === "new" && (
        <NewAccount
          close={close}
          save={(a, password) =>
            done(
              api.create(a, password),
              `${a.name} can sign in now as ${a.username}.`,
            )
          }
        />
      )}
      {dialog?.kind === "edit" && account && (
        <EditAccount
          account={account}
          self={account.id === api.self}
          close={close}
          reset={() => show({ kind: "reset", account })}
          save={(changes) =>
            Object.keys(changes).length
              ? done(
                  api.update(account, changes),
                  `Saved the account of ${changes.name ?? account.name}.`,
                )
              : Promise.resolve(close())
          }
        />
      )}
      {dialog?.kind === "reset" && account && (
        <ResetPassword
          account={account}
          close={close}
          save={(password) =>
            done(
              api.reset(account, password),
              `${account.name} has a new password.`,
            )
          }
        />
      )}
    </>
  );
}
