import { useState, useEffect, useRef } from "react";
import {
  types,
  categories,
  states,
  priorities,
  type Ticket,
  type Draft,
  type Links,
} from "./model";
import { Icon, type IconName } from "./icons";
import { Ending, Message, Priority, Select, Status, age } from "./ui";
import type { Change, Store } from "./source";
export function Create({
  store,
  close,
  save,
}: {
  store: Store;
  close: () => void;
  save: (d: Draft) => Promise<unknown>;
}) {
  const { staff, api, requesters } = store;
  const [problem, report] = useState(""),
    [busy, wait] = useState(false),
    [people, suggest] = useState<string[]>([]);
  const ref = useRef<HTMLDialogElement>(null);
  useEffect(() => {
    ref.current?.showModal();
    ref.current?.querySelector("input")?.focus();
  }, []);
  const [draft, set] = useState<Draft>({
    subject: "",
    description: "",
    requester: "",
    type: "Incident",
    priority: "Normal",
    owner: store.owners[0],
    category: categories[0],
  });
  useEffect(() => {
    if (!requesters) return;
    let current = true;
    const timer = setTimeout(
      () =>
        requesters(draft.requester).then(
          (names) => current && suggest(names),
          () => {},
        ),
      150,
    );
    return () => {
      current = false;
      clearTimeout(timer);
    };
  }, [draft.requester]);
  return (
    <dialog ref={ref} onCancel={close} aria-label="New ticket">
      <form
        onSubmit={(e) => {
          e.preventDefault();
          if (busy) return;
          wait(true);
          report("");
          save({
            ...draft,
            subject: draft.subject.trim(),
            requester: draft.requester.trim(),
            description: draft.description.trim(),
          }).catch((error: Error) => {
            report(error.message);
            wait(false);
          });
        }}
      >
        <header>
          <h2>New ticket</h2>
          <button
            type="button"
            className="quiet icon-only"
            aria-label="Close"
            onClick={close}
          >
            <Icon name="close" />
          </button>
        </header>
        <p>
          {api ? "Lab prototype" : "Local demo"} · Use fictional information
          only.
        </p>
        <Ending ends={store.ends} extend={store.extend} />
        {problem && <Message kind="error">{problem}</Message>}
        {(staff
          ? (["subject", "requester", "description"] as const)
          : (["subject", "description"] as const)
        ).map((k) => {
          const props = {
            required: true,
            value: draft[k],
            onChange: (
              e: React.ChangeEvent<HTMLInputElement | HTMLTextAreaElement>,
            ) => {
              e.target.setCustomValidity(
                e.target.value.trim() ? "" : "Enter text",
              );
              set({ ...draft, [k]: e.target.value });
            },
          };
          return (
            <label key={k}>
              {k === "subject"
                ? "Title"
                : k === "requester"
                  ? "Requester"
                  : "Description"}
              {k === "description" ? (
                <textarea {...props} maxLength={10000} />
              ) : (
                <input
                  {...props}
                  autoFocus={k === "subject"}
                  maxLength={k === "requester" && api ? 150 : 120}
                  list={k === "requester" && api ? "people" : undefined}
                />
              )}
            </label>
          );
        })}
        {api && staff && (
          <datalist id="people">
            {people.map((x) => (
              <option key={x} value={x} />
            ))}
          </datalist>
        )}
        <div className="pairs">
          {(
            [
              ["type", types],
              ["priority", priorities],
              ["owner", store.owners],
              ["category", categories],
            ] as const
          )
            .filter(([k]) => staff || k === "type" || k === "category")
            .map(([k, items]) => (
              <label key={k}>
                {k === "owner" ? "Assignee" : k}
                <Select
                  label={k}
                  items={items}
                  value={draft[k]}
                  set={(v) => set({ ...draft, [k]: v })}
                />
              </label>
            ))}
        </div>
        <footer>
          <button type="button" onClick={close}>
            Cancel
          </button>
          <button className="primary" disabled={busy}>
            Create ticket
          </button>
        </footer>
      </form>
    </dialog>
  );
}
const signs: Record<string, IconName> = {
  "Public reply": "reply",
  Created: "plus",
};
export function Detail({
  t,
  links,
  store,
}: {
  t: Ticket;
  links: Links;
  store: Store;
}) {
  const { staff, api } = store;
  const [note, setNote] = useState(false),
    [drafts, setDrafts] = useState(["", ""]),
    [remote, preview] = useState(false),
    [busy, wait] = useState(false);
  const body = drafts[Number(note)];
  const write = (value: string) =>
    setDrafts((all) => all.map((d, i) => (i === Number(note) ? value : d)));
  /** One change at a time. The store shows a failure, and typed text stays. */
  const run = (action: Promise<unknown>, done?: () => void) => {
    wait(true);
    action.then(done, () => {}).finally(() => wait(false));
  };
  const change = (key: Change, v: string) => run(store.change(t, key, v));
  const choices = {
    state: t.next
      ? states.filter((s) => s === t.state || t.next!.includes(s))
      : states,
    // Someone may still own a ticket after losing the agent role.
    owner: store.owners.includes(t.owner)
      ? store.owners
      : [t.owner, ...store.owners],
    priority: priorities,
  };
  return (
    <>
      <div className="hero">
        <div className="line">
          <strong>{t.id}</strong>
          <Status value={t.state} />
        </div>
        <h1>{t.subject}</h1>
        <p>
          {t.requester} · {t.type} · {t.category} · {t.source}
        </p>
      </div>
      <div className="detail">
        <article className="panel plain about">{t.description}</article>
        <section className="side">
          <article className="panel">
            <h2>Ticket details</h2>
            {staff ? (
              <div className="controls">
                {(
                  [
                    ["state", "Status"],
                    ["owner", "Assignee"],
                    ["priority", "Priority"],
                  ] as const
                ).map(([k, label]) => (
                  <label key={k}>
                    {label}
                    <Select
                      label={label}
                      items={choices[k]}
                      value={t[k]}
                      disabled={busy}
                      set={(v) => change(k, v)}
                    />
                  </label>
                ))}
                <button
                  className="primary"
                  disabled={busy}
                  onClick={() =>
                    change(
                      "state",
                      t.state === "Resolved" ? "Open" : "Resolved",
                    )
                  }
                >
                  {t.state === "Resolved" ? "Reopen" : "Resolve ticket"}
                </button>
              </div>
            ) : (
              <dl className="facts">
                <div>
                  <dt>Status</dt>
                  <dd>
                    <Status value={t.state} />
                  </dd>
                </div>
                <div>
                  <dt>Assignee</dt>
                  <dd>{t.owner}</dd>
                </div>
                <div>
                  <dt>Priority</dt>
                  <dd>
                    <Priority value={t.priority} />
                  </dd>
                </div>
              </dl>
            )}
          </article>
          {!!t.links?.length && (
            <article className="panel">
              <h2>References</h2>
              {t.links.map((x) => (
                <p key={x}>{x}</p>
              ))}
              <small>Text from other systems, never a link.</small>
            </article>
          )}
          {links.Endpoint && t.device && (
            <article className="panel">
              <h2>Linked device</h2>
              <p>{t.device} · Windows 11</p>
              <details>
                <summary>
                  <Icon name="arrow" />
                  Device details
                </summary>
                <p>Demo notebook · 16 GB RAM · Lab inventory</p>
              </details>
              {links.Remote && (
                <>
                  <button className="wide" onClick={() => preview(true)}>
                    Remote preview
                  </button>
                  {remote && (
                    <p role="status">Simulation only · No session started.</p>
                  )}
                </>
              )}
            </article>
          )}
        </section>
        <section className="talk">
          {/* Text for the team must never be mistaken for a reply: another surface, a dashed line, a lock and another button. */}
          <article className={"panel" + (note ? " note" : "")}>
            {staff ? (
              <div className="tabs">
                {(
                  [
                    ["Public reply", "reply"],
                    ["Internal note", "lock"],
                  ] as const
                ).map(([x, icon], i) => (
                  <button
                    key={x}
                    aria-pressed={note === !!i}
                    onClick={() => setNote(!!i)}
                  >
                    <Icon name={icon} />
                    {x}
                  </button>
                ))}
              </div>
            ) : (
              <h2>Reply</h2>
            )}
            <textarea
              aria-label="Comment"
              placeholder={note ? "Write an internal note…" : "Write a reply…"}
              maxLength={10000}
              value={body}
              onChange={(e) => write(e.target.value)}
            />
            <div className="row">
              <small>
                {!api
                  ? "Demo only · Nothing is sent"
                  : note
                    ? "Only agents can see this"
                    : staff
                      ? "The requester can see this"
                      : "Your support team can see this"}
              </small>
              <button
                className="primary"
                disabled={busy || !body.trim()}
                onClick={() =>
                  run(store.comment(t, body.trim(), note), () => write(""))
                }
              >
                {note && <Icon name="lock" />}
                {note ? "Add note" : "Add reply"}
              </button>
            </div>
          </article>
          <article className="panel">
            <h2>Timeline</h2>
            {t.history.map((x, i) => {
              const internal = x.kind === "Internal note" || x.internal;
              return (
                <div
                  className={
                    "event" +
                    (internal
                      ? " note"
                      : x.kind.endsWith("reply")
                        ? ""
                        : " recorded")
                  }
                  key={i}
                >
                  {!internal && <Icon name={signs[x.kind] ?? "change"} />}
                  <div className="row">
                    <b>
                      {internal ? (
                        <span className="tag">
                          <Icon name="lock" />
                          {x.kind}
                        </span>
                      ) : (
                        x.kind
                      )}
                      {x.by && (internal ? <span>{x.by}</span> : " · " + x.by)}
                    </b>
                    <small title={new Date(x.time).toLocaleString()}>
                      {age(x.time)}
                    </small>
                  </div>
                  <div className="plain">{x.text}</div>
                </div>
              );
            })}
            {store.older && (
              <button className="wide" onClick={store.older}>
                Show older entries
              </button>
            )}
          </article>
        </section>
      </div>
    </>
  );
}
