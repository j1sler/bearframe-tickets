import { useEffect, useState, type ReactNode } from "react";
import { client, type SignedIn } from "./api";
import { NewPassword } from "./Accounts";
import { Lockup, Message } from "./ui";

const reasons: Record<string, string> = {
  cancelled: "Signing in with Microsoft was cancelled.",
  unavailable:
    "Microsoft cannot be reached right now. Local accounts still work.",
  busy: "Too many people are signing in right now. Try again in a minute.",
  no_role:
    "Your Microsoft account has no access to this app. Ask your administrator for a role.",
  not_in_directory:
    "Your account is not in the directory groups for this app. Ask your administrator.",
  blocked: "Your account is blocked here. Ask your administrator.",
  directory_stale:
    "The directory has not been updated for too long. Ask your administrator.",
  link_conflict:
    "Your Microsoft account does not match the account here. Ask your administrator.",
  wrong_tenant: "This Microsoft account belongs to another organization.",
  outdated: "Your access was changed at the same moment. Try again.",
  other_person: "That was a different account. Your sign-in was not extended.",
  session_over: "This sign-in has already ended. Sign in again.",
  limit_reached:
    "This sign-in cannot get any longer. Save your work, then sign out and in again.",
};
/** After these, the session on the other page is over too. */
const ended = ["session_over", "no_role", "blocked", "directory_stale"];
const failed = "Signing in with Microsoft did not work. Try again.";
/** The answer the server put in the address. It is used once and does not stay there. */
const answer = (name: string) => {
  const code = new URLSearchParams(location.search).get(name);
  if (code) history.replaceState(null, "", "/");
  return code;
};

client.linked = answer("ticket") ?? "";
/** Just back from Microsoft and signed in. */
let arrived = false;
export const extended = answer("extend");
/** The end of the small window. The page that opened it hears about it and goes on. */
export function Extended() {
  const good = extended === "done";
  useEffect(() => {
    const tabs = new BroadcastChannel("ticketweave-session");
    tabs.postMessage("extended");
    tabs.close();
    if (good) window.close();
  }, []);
  return (
    <div className="signin panel">
      <Lockup />
      <h1>{good ? "You stay signed in" : "Not extended"}</h1>
      {!good && <Message kind="error">{reasons[extended!] ?? failed}</Message>}
      <p>
        {good
          ? "You can close this window."
          : ended.includes(extended!)
            ? "Close this window and sign in again on the other page."
            : "Close this window. What you typed is still on the other page."}
      </p>
    </div>
  );
}

/** The first page after someone else has set the password. The server allows nothing else either. */
function FirstPassword({ session }: { session: SignedIn }) {
  const [given, setGiven] = useState(""),
    [next, setNext] = useState(""),
    [again, setAgain] = useState(""),
    [problem, report] = useState(""),
    [busy, wait] = useState(false);
  const act = (action: () => Promise<unknown>) => {
    wait(true);
    report("");
    action().catch((e: Error) => {
      report(e.message);
      wait(false);
    });
  };
  return (
    <form
      className="signin panel"
      onSubmit={(e) => {
        e.preventDefault();
        if (next !== again)
          return report("The two new passwords are different.");
        act(() => client.changePassword(given, next, session.id));
      }}
    >
      <Lockup />
      <h1>Choose your password</h1>
      <p>
        Hello {session.user.displayName}. Your administrator knows the password
        you signed in with, so please choose your own now.
      </p>
      {problem && <Message kind="error">{problem}</Message>}
      <label>
        Password you were given
        <input
          type="password"
          autoComplete="current-password"
          required
          autoFocus
          maxLength={256}
          value={given}
          onChange={(e) => setGiven(e.target.value)}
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
      <button className="primary wide" disabled={busy}>
        Save and continue
      </button>
      <button
        type="button"
        className="wide"
        disabled={busy}
        onClick={() => act(() => client.signOut(session.id))}
      >
        Sign out
      </button>
    </form>
  );
}

export function SignIn({
  children,
}: {
  children: (session: SignedIn) => ReactNode;
}) {
  const [session, set] = useState<SignedIn | null>(),
    [problem, report] = useState(() => {
      const code = answer("signin");
      arrived = code === "done";
      return code && !arrived ? (reasons[code] ?? failed) : "";
    }),
    [busy, wait] = useState(false),
    [ended, end] = useState("");
  useEffect(() => {
    let known: SignedIn | null = null; // Who was signed in before, for the message.
    let first = true; // The reason from the address is still on the screen.
    client.changed = (next, trouble = "") => {
      if (next !== undefined) {
        end(
          !known || next
            ? ""
            : known.microsoft
              ? "You are signed out here, but not at Microsoft. On a shared computer, sign out there too."
              : "You are signed out.",
        );
        known = next;
        if (!first || trouble) report(trouble);
        first = false;
      }
      set(next);
    };
    const ask = (changed = false) =>
      void client.session(changed).catch(() => {}); // Reported above.
    const look = () => ask();
    client.tabs = new BroadcastChannel("ticketweave-session");
    client.tabs.onmessage = ({ data }) => {
      if (data === "extended") return ask(true);
      // Someone may have signed in with Microsoft. If that cannot be found out, nothing may stay on the screen.
      if (data === "arrived")
        return void client.session(true).catch(() => {
          client.leave();
          ask(true);
        });
      // Late news about the sign-in this tab already has. Its drafts should survive that.
      if (data && data === client.current?.id) return;
      client.leave();
      ask(true);
    };
    window.addEventListener("focus", look);
    // The cookie is another one now, and only this tab knows. The others check it themselves, whatever happens here.
    if (arrived) client.tabs.postMessage("arrived");
    ask();
    return () => {
      window.removeEventListener("focus", look);
      client.tabs?.close();
    };
  }, []);
  if (session === undefined)
    return (
      <p role="status" className="empty checking">
        Checking who is signed in…
      </p>
    );
  if (session?.user.mustChangePassword)
    return <FirstPassword key={session.id} session={session} />;
  if (session) return children(session);
  const { microsoft } = client;
  return (
    <form
      className="signin panel"
      onSubmit={async (e) => {
        e.preventDefault();
        const form = e.currentTarget,
          data = new FormData(form);
        wait(true);
        report("");
        try {
          await client.signIn(
            String(data.get("username")).trim().toLowerCase(),
            String(data.get("password")),
          );
        } catch (error) {
          report((error as Error).message);
          form.querySelector<HTMLInputElement>("[name=password]")!.value = "";
        } finally {
          wait(false);
        }
      }}
    >
      <Lockup />
      <h1>Sign in</h1>
      {problem ? (
        <Message kind="error">{problem}</Message>
      ) : (
        ended && <p role="status">{ended}</p>
      )}
      {microsoft !== "off" && (
        <>
          <button
            type="button"
            className="primary wide"
            disabled={busy}
            onClick={() => location.assign("/signin/microsoft")}
          >
            Sign in with Microsoft
          </button>
          {microsoft === "test" && (
            <small className="under">
              Leads to a test server, not to Microsoft
            </small>
          )}
          <div className="or">or with a local account</div>
        </>
      )}
      <label>
        Username
        <input
          name="username"
          autoComplete="username"
          autoCapitalize="none"
          spellCheck={false}
          maxLength={64}
          required
          autoFocus={microsoft === "off"}
        />
      </label>
      <label>
        Password
        <input
          name="password"
          type="password"
          autoComplete="current-password"
          maxLength={256}
          required
        />
      </label>
      <button
        className={microsoft === "off" ? "primary wide" : "wide"}
        disabled={busy}
      >
        Sign in
      </button>
      <small>
        Lab prototype {__VERSION__} · Use fictional information only
      </small>
    </form>
  );
}
