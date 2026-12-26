import { useEffect, useState } from "react";
import type {
  Accounts,
  Directory as Status,
  DirectoryChange,
  DirectoryRun,
} from "./source";
import { Form } from "./Accounts";
import { Icon, Mark } from "./icons";
import { age, Message } from "./ui";

const problems: Record<string, string> = {
  unreachable_or_untrusted:
    "The domain controller did not answer, or its certificate does not match your CA or its name.",
  sign_in_refused: "The directory refused the connector's account.",
  password_missing: "The password file of the connector is empty.",
  ca_missing: "The file with your CA certificate is empty.",
  ca_invalid: "The file with your CA certificate cannot be used.",
  group_missing: "One of the two groups does not exist under the given name.",
  attribute_missing:
    "The connector's account may not read everything it needs.",
  read_failed: "Reading the directory was interrupted.",
  too_slow: "Reading the directory took too long.",
  changed_while_reading: "The directory changed while it was read.",
  several_domains: "The search covers more than one domain.",
  other_domain: "The list came from another domain than before.",
  directory_off:
    "The connector is turned off on this server. Nothing was changed.",
  too_old: "The list was too old when the server got to it.",
  superseded: "A newer list was already there.",
  snapshot_invalid: "The connector handed in a list that cannot be right.",
  too_many_losses: "Too many people would lose rights. Nothing was changed.",
  too_many_agents:
    "Many people would become agents, who see all tickets. Nothing was changed.",
};
const says: Record<string, (x: DirectoryChange) => string> = {
  create: (x) => `New ${x.detail?.toLowerCase()}`,
  rename: (x) => (x.detail === x.name ? "New username" : `Was ${x.detail}`),
  role: (x) => `Now ${x.detail?.toLowerCase()}`,
  block: (x) =>
    x.detail === "disabled"
      ? "Blocked, disabled or expired in the directory"
      : "Blocked, no longer in a group",
  unblock: (x) => `Access again as ${x.detail?.toLowerCase()}`,
  conflict: (x) =>
    x.detail === "username_taken"
      ? "Username already exists here. Nothing was linked"
      : x.detail === "microsoft_account"
        ? "Already has an account from Microsoft. Nothing was linked"
        : x.detail === "security_id_taken"
          ? "Its security ID belongs to someone else here. Nothing was linked"
          : "Its security ID has changed. Blocked until this is clear",
};
const people = (n: number) => (n === 1 ? "1 person" : `${n} people`);
const conflicts = (n: number) => (n === 1 ? "1 conflict" : `${n} conflicts`);

/** Everything one run changed or would change, page by page. */
function Changes({ api, run }: { api: Accounts; run: DirectoryRun }) {
  const [page, more] = useState(1),
    [tries, again] = useState(0),
    [list, set] = useState<{
      items: DirectoryChange[];
      total: number;
      page: number;
    }>(),
    [problem, report] = useState("");
  useEffect(() => {
    const stop = new AbortController();
    api.directoryChanges(run.id, page, stop.signal).then(
      (found) =>
        stop.signal.aborted ||
        set((before) => ({
          items: [...(before?.items ?? []), ...found.items],
          total: found.total,
          page,
        })),
      (e: Error) => stop.signal.aborted || report(e.message),
    );
    return () => stop.abort();
  }, [run.id, page, tries]);
  return (
    <article className="panel">
      <h2>
        {run.trial || run.outcome === "stopped" ? "Would change" : "Changed"}
        {!!list?.total && <small className="count">{list.total}</small>}
      </h2>
      {problem && <Message kind="error">{problem}</Message>}
      {list?.items.map((x, i) => (
        <div key={i} className="activity">
          <small>{x.username}</small>
          <div>
            {x.name}
            <small>{says[x.kind]?.(x)}</small>
          </div>
          {x.kind === "conflict" && (
            <span className="badge">
              <Mark name="review" />
              Conflict
            </span>
          )}
        </div>
      ))}
      {list && !list.total && <p>Nothing had to be changed.</p>}
      {problem ? (
        <button
          className="wide"
          onClick={() => {
            report("");
            again(tries + 1);
          }}
        >
          Try again
        </button>
      ) : (
        list &&
        list.items.length < list.total && (
          <button
            className="wide"
            disabled={list.page !== page}
            onClick={() => more(page + 1)}
          >
            Show more · {list.items.length} of {list.total}
          </button>
        )
      )}
    </article>
  );
}

export function Directory({
  api,
  back,
  tell,
}: {
  api: Accounts;
  back: () => void;
  tell: (text: string) => void;
}) {
  const [status, set] = useState<Status>(),
    [problem, report] = useState(""),
    // The run as it was when the dialog was opened. A newer one must not slip in under it.
    [asking, ask] = useState<DirectoryRun>(),
    [revision, refresh] = useState(0);
  useEffect(() => {
    const stop = new AbortController();
    const load = () =>
      api.directory(stop.signal).then(
        (s) => {
          if (stop.signal.aborted) return;
          set(s);
          report("");
        },
        (e: Error) => stop.signal.aborted || report(e.message),
      );
    void load();
    const timer = setInterval(load, 30000);
    return () => {
      clearInterval(timer);
      stop.abort();
    };
  }, [revision]);
  const run = status?.waiting ?? status?.runs[0];
  const expired = !!status?.expires && status.expires < Date.now();
  // Green only for a list that is in use, current and complete. A stopped run and conflicts wait for a person, a trial is
  // neither good nor bad.
  const mark =
    run?.outcome === "stopped"
      ? "review"
      : run?.outcome === "failed" || expired
        ? "critical"
        : run?.conflicts
          ? "review"
          : "healthy";
  return (
    <>
      <button className="back" onClick={back}>
        <Icon name="back" />
        Back to Accounts
      </button>
      <div className="title below">
        <h1>Directory</h1>
      </div>
      {problem && <Message kind="error">{problem}</Message>}
      {status && !run && (
        <p className="panel empty">
          No directory is connected. People are managed on the Accounts page.
        </p>
      )}
      {status && run && (
        <>
          <article className="panel">
            <div className="row">
              <h2>Active Directory</h2>
              {expired && run.outcome === "stopped" && (
                <span className="badge">
                  <Mark name="critical" />
                  Access ended
                </span>
              )}
              <span className="badge">
                {mark === "healthy" && run.trial ? (
                  <Icon name="done" />
                ) : (
                  <Mark name={mark} />
                )}
                {run.outcome === "stopped"
                  ? run.trial
                    ? "Would need approval"
                    : status.waiting
                      ? "Waiting for approval"
                      : "Waits for a new list"
                  : run.outcome === "failed"
                    ? "Last run failed"
                    : expired
                      ? "Out of date"
                      : run.trial
                        ? "Trial finished"
                        : "Up to date"}
                {run.outcome === "done" &&
                  !expired &&
                  !!run.conflicts &&
                  `, ${conflicts(run.conflicts)}`}
              </span>
            </div>
            {run.error && <p>{problems[run.error] ?? "Unexpected error."}</p>}
            <div className="figures">
              <p>
                With access
                <b>{people(status.active)}</b>
              </p>
              <p>
                Last good run
                <b>{status.good ? age(status.good) : "Never"}</b>
              </p>
              <p>
                {expired ? "Access ended" : "Access without a new run until"}
                <b>
                  {status.expires
                    ? new Date(status.expires).toLocaleString([], {
                        dateStyle: "short",
                        timeStyle: "short",
                      })
                    : "–"}
                </b>
              </p>
            </div>
            <p>
              {status.canSignIn
                ? "People from the directory sign in with Microsoft."
                : "People from the directory cannot sign in yet. Agents can already create tickets for them."}
              {expired &&
                " Their rights are suspended until a run succeeds. Local accounts are not affected."}
            </p>
            {status.waiting && (
              <button className="primary" onClick={() => ask(status.waiting)}>
                Review and approve…
              </button>
            )}
          </article>
          <Changes key={run.id} api={api} run={run} />
          <article className="panel">
            <h2>Runs</h2>
            {status.runs.map((r) => (
              <div key={r.id} className="activity">
                <small>{r.trial ? "Trial" : "Run"}</small>
                <div>
                  {r.outcome === "done"
                    ? `${people(r.found)}, ${r.changes} changes`
                    : r.outcome === "stopped"
                      ? "Needs an approval"
                      : "Failed"}
                  <small>
                    {r.error && !r.approvedBy
                      ? (problems[r.error] ?? "Unexpected error.")
                      : r.conflicts
                        ? `${conflicts(r.conflicts)}.`
                        : "No conflicts."}
                    {r.approvedBy && ` Approved by ${r.approvedBy}.`}
                  </small>
                </div>
                <small title={new Date(r.time).toLocaleString()}>
                  {age(r.time)}
                </small>
              </div>
            ))}
          </article>
        </>
      )}
      {asking && (
        <Form
          title="Approve this change?"
          action="Approve and apply"
          close={() => ask(undefined)}
          save={async () => {
            await api.approve(asking.id).finally(() => refresh((x) => x + 1));
            ask(undefined);
            tell("The changes from the directory are applied.");
          }}
        >
          {!!asking.losses && (
            <p>
              <b>
                {asking.losses} of {people(asking.active)}
              </b>{" "}
              lose access or the agent role.
            </p>
          )}
          {!!asking.newAgents && (
            <p>
              <b>{people(asking.newAgents)}</b> become agents and see all
              tickets.
            </p>
          )}
          <p>
            Check the list first. A wrong group or a moved folder in the
            directory looks exactly like this. Exactly the listed changes are
            applied, right away. Tickets stay.
          </p>
        </Form>
      )}
    </>
  );
}
