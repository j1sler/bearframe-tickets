import { useEffect, useRef, useState } from "react";
import type { Connection, Connections, Module } from "./source";
import { Form } from "./Accounts";
import { AppIcon, Icon, Mark, type AppName } from "./icons";
import { age, Message } from "./ui";

/**
 * On and off are the position of a switch. They do not say that a connection works, so there is no green. Something that
 * is on stays on where the server accepts nothing. On another server its key would work again.
 */
const State = ({ on, allowed }: { on: boolean; allowed: boolean }) => (
  <span className="badge">
    {on ? <Icon name="power" /> : <Mark name="off" />}
    {!on ? "Turned off" : allowed ? "On" : "On, but not accepted here"}
  </span>
);
/** By type and not by name, because the database keeps the names of its first start. */
const icons: Record<string, AppName> = {
  endpoint: "Endpoint",
  monitor: "Monitor",
  security: "Security",
};

const Limited = ({ at }: { at?: number }) =>
  at ? (
    <p>
      The limit of new tickets was last reached{" "}
      <span title={new Date(at).toLocaleString()}>{age(at).toLowerCase()}</span>
      .
    </p>
  ) : null;

/** The only time anybody sees a key. Only its button closes this, so that it does not get lost by accident. */
function Key({
  name,
  value,
  close,
}: {
  name: string;
  value: string;
  close: () => void;
}) {
  const [copied, done] = useState(false),
    field = useRef<HTMLInputElement>(null);
  return (
    <Form
      title={"Key for " + name}
      action="I have copied it"
      close={close}
      save={async () => close()}
      final
    >
      <Message kind="warning" live={false}>
        This key is shown only now. Nobody can look it up later, only make a new
        one.
      </Message>
      <label>
        Key
        <input
          ref={field}
          readOnly
          data-secret
          spellCheck={false}
          value={value}
          onFocus={(e) => e.target.select()}
        />
      </label>
      <div className="line under">
        <small>Keep it like a password. Whoever has it can make tickets.</small>
        <button
          type="button"
          onClick={() =>
            navigator.clipboard
              .writeText(value)
              .then(() => done(true))
              .catch(() => field.current?.focus())
          }
        >
          {copied ? "Copied" : "Copy"}
        </button>
      </div>
      <label>
        Address
        <input
          readOnly
          value={location.origin}
          onFocus={(e) => e.target.select()}
        />
      </label>
      <p>Enter both in BearFrame Monitor on this PC.</p>
    </Form>
  );
}

function NewConnection({
  save,
  close,
}: {
  save: (name: string) => Promise<unknown>;
  close: () => void;
}) {
  const [name, set] = useState("BearFrame Monitor");
  return (
    <Form
      title="New connection"
      action="Create connection"
      close={close}
      save={() => save(name.trim())}
    >
      <p>
        Lets BearFrame Monitor on this PC make a ticket for every outage, and
        add a note when it is over. It cannot read or change anything.
      </p>
      <label>
        Name
        <input
          required
          maxLength={80}
          autoComplete="off"
          value={name}
          onChange={(e) => set(e.target.value)}
        />
      </label>
      <small className="under">Shown as the requester of its tickets</small>
    </Form>
  );
}

function Manage({
  api,
  allowed,
  tell,
}: {
  api: Connections;
  /** Whether the server accepts messages. If not, connections can only be turned off or retired. */
  allowed: boolean;
  tell: (text: string) => void;
}) {
  const [list, set] = useState<Connection[]>(),
    [revision, refresh] = useState(0),
    [problem, report] = useState(""),
    [busy, wait] = useState(false),
    [dialog, show] = useState<{
      kind: "new" | "renew" | "retire";
      connection?: Connection;
    }>(),
    [key, reveal] = useState<{ name: string; value: string }>();
  useEffect(() => {
    const stop = new AbortController();
    const look = () =>
      api.list(stop.signal).then(
        (found) => stop.signal.aborted || set(found),
        (e: Error) => stop.signal.aborted || report(e.message),
      );
    void look();
    const timer = setInterval(look, 30000);
    return () => {
      clearInterval(timer);
      stop.abort();
    };
  }, [revision]);
  const c = dialog?.connection;
  const close = () => show(undefined);
  /** The list is read again also after a failure, because someone else may have changed something. */
  const run = <T,>(action: Promise<T>) =>
    action.finally(() => refresh((x) => x + 1));
  const reading = async (name: string, action: Promise<string>) => {
    const value = await run(action);
    close();
    reveal({ name, value });
  };
  return (
    <>
      <div className="row section">
        <h2>Connections</h2>
        {allowed && (
          <button onClick={() => show({ kind: "new" })}>
            <Icon name="plus" />
            New connection
          </button>
        )}
      </div>
      {problem && (
        <Message kind="error" close={() => report("")}>
          {problem}
        </Message>
      )}
      {list?.map((x) => (
        <article key={x.id} aria-label={x.name} className="panel module">
          <AppIcon name="Monitor" />
          <div>
            <h2>{x.name}</h2>
            <p>
              {x.last
                ? "Last message " + age(x.last).toLowerCase()
                : "No message yet"}{" "}
              · Key from{" "}
              {new Date(x.keyCreated).toLocaleDateString("en-GB", {
                dateStyle: "long",
              })}
            </p>
            <Limited at={x.limited} />
          </div>
          <State on={x.enabled} allowed={allowed} />
          <div className="actions">
            {(allowed || x.enabled) && (
              <button
                disabled={busy}
                onClick={() => {
                  wait(true);
                  report("");
                  run(api.turn(x, !x.enabled))
                    .then(
                      () =>
                        tell(
                          `${x.name} is turned ${x.enabled ? "off. Its key does not work until you turn it on again" : "on"}.`,
                        ),
                      (e: Error) => report(e.message),
                    )
                    .finally(() => wait(false));
                }}
              >
                {x.enabled ? "Turn off" : "Turn on"}
              </button>
            )}
            {allowed && (
              <button onClick={() => show({ kind: "renew", connection: x })}>
                New key…
              </button>
            )}
            <button onClick={() => show({ kind: "retire", connection: x })}>
              Retire…
            </button>
          </div>
        </article>
      ))}
      {list && !list.length && (
        <p className="panel">
          There is none yet. Tickets work without any other product.
        </p>
      )}
      {dialog?.kind === "new" && (
        <NewConnection
          close={close}
          save={(name) => reading(name, api.create(name))}
        />
      )}
      {dialog?.kind === "renew" && c && (
        <Form
          title={"New key for " + c.name}
          action="Make a new key"
          close={close}
          save={() => reading(c.name, api.renew(c))}
        >
          <p>
            The present key stops working at once. Until BearFrame Monitor has
            the new one, its messages wait there. Known outages keep their
            tickets.
          </p>
        </Form>
      )}
      {dialog?.kind === "retire" && c && (
        <Form
          title={"Retire " + c.name}
          action="Retire connection"
          close={close}
          save={async () => {
            await run(api.retire(c));
            close();
            tell(`${c.name} is retired. Its tickets are still here.`);
          }}
        >
          <p>
            Its key stops working for good, and this cannot be undone. All its
            tickets and their history stay. To stop it only for a while, turn it
            off instead.
          </p>
        </Form>
      )}
      {key && (
        <Key
          name={key.name}
          value={key.value}
          close={() => reveal(undefined)}
        />
      )}
    </>
  );
}

/** Everyone on the staff sees what is connected. Administrators manage it. */
export function Integrations({
  modules,
  api,
  tell,
}: {
  modules: Module[];
  api?: Connections;
  tell: (text: string) => void;
}) {
  const allowed = modules.some((m) => m.eventsAllowed);
  return (
    <>
      {modules.length > 0 && !allowed && (
        <p className="panel remark">
          <Mark name="off" />
          <span>
            This server does not accept messages from BearFrame Monitor. Only
            Monitor on the same PC may send them, and this server was not
            started for one PC alone. That is on purpose where other computers
            can reach it. Connections from before do not work here either. If
            this server runs with HTTPS for your own PC only, see “HTTPS” in
            backend/README.md.
          </span>
        </p>
      )}
      {api ? (
        <Manage api={api} allowed={allowed} tell={tell} />
      ) : (
        <p className="panel">
          Tickets work without any other product.
          {allowed &&
            " An administrator can let BearFrame Monitor make tickets for outages."}
        </p>
      )}
      {modules
        .filter((m) => !api || !m.configured)
        .map((m) => (
          <article key={m.name} className="panel module">
            {icons[m.type] ? (
              <AppIcon name={icons[m.type]} />
            ) : (
              <span className="app-icon other">
                <Icon name="plug" />
              </span>
            )}
            <div>
              <h2>{m.name}</h2>
              <Limited at={m.limited} />
            </div>
            {m.configured ? (
              <State on={m.enabled} allowed={allowed} />
            ) : (
              <span className="badge">
                <Mark name="off" />
                Not configured
              </span>
            )}
          </article>
        ))}
    </>
  );
}
