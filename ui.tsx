import { useEffect, useState, type ReactNode } from "react";
import { priorities, states } from "./model";
import { Icon, Mark } from "./icons";

export function Avatar({ name }: { name: string }) {
  return (
    <span
      aria-hidden="true"
      className={"avatar" + (name === "Unassigned" ? " nobody" : "")}
    >
      {name === "Unassigned" ? (
        <Icon name="user" />
      ) : (
        name
          .split(" ")
          .map((x) => x[0])
          .filter((x) => /\p{L}/u.test(x)) // "Lena Park (Sales)" is LP.
          .slice(0, 2)
          .join("")
      )}
    </span>
  );
}
/** Where the work on a ticket stands. That is not a health status, so it has a line icon and no color, also when resolved. */
export function Status({ value }: { value: string }) {
  return (
    <span className="badge">
      <Icon
        name={
          (["open", "progress", "clock", "done"] as const)[
            states.indexOf(value)
          ]
        }
      />
      {value}
    </span>
  );
}
/** One to four white bars, like the severity in BearFrame Security. Urgent is important, but nothing is broken because of it. */
export function Priority({ value }: { value: string }) {
  return (
    <span className="priority">
      <i className={"p" + priorities.indexOf(value)} aria-hidden="true">
        <b />
        <b />
        <b />
        <b />
      </i>
      {value}
    </span>
  );
}
export const BrandWordmark = () => (
  <picture className="brand-wordmark">
    <source
      media="(forced-colors: active) and (prefers-color-scheme: light)"
      srcSet="/brand/bearframe-bear-navy.svg"
    />
    <img src="/brand/bearframe-bear-color.svg" alt="BearFrame" />
  </picture>
);
export const Lockup = () => (
  <span className="lockup">
    <BrandWordmark />
    <span>Tickets</span>
  </span>
);
/** Red and orange are real bad news. That something was saved is not a health status and gets a plain check mark. */
export function Message({
  kind,
  children,
  end,
  close,
  live = true,
}: {
  kind: "error" | "warning" | "done";
  children: ReactNode;
  end?: ReactNode;
  close?: () => void;
  /** False: it is part of the page and not news. */
  live?: boolean;
}) {
  return (
    <div
      role={live ? (kind === "error" ? "alert" : "status") : undefined}
      className={"message " + kind}
    >
      {kind === "done" ? (
        <Icon name="done" />
      ) : (
        <Mark name={kind === "error" ? "critical" : "warning"} />
      )}
      <span>{children}</span>
      {end}
      {close && (
        <button
          type="button"
          className="quiet icon-only"
          aria-label="Dismiss message"
          onClick={close}
        >
          <Icon name="close" />
        </button>
      )}
    </div>
  );
}

export interface Column<T> {
  name: string;
  cell: (row: T) => ReactNode;
  title?: (row: T) => string;
  /** It speaks for itself, so a card shows it without its name. */
  lead?: boolean;
}
/** Rows turn into labelled cards where they do not fit. That drops the built-in roles, so they are written out. */
export function Table<T>({
  label,
  columns,
  rows,
  rowKey,
  pick,
  empty,
}: {
  label: string;
  columns: Column<T>[];
  rows: readonly T[];
  rowKey: (row: T) => string;
  pick: (row: T) => void;
  empty: ReactNode;
}) {
  return (
    <div className={"table" + (columns.length < 5 ? " few" : "")}>
      <table role="table" aria-label={label}>
        <thead role="rowgroup">
          <tr role="row">
            {columns.map((c) => (
              <th key={c.name} role="columnheader" scope="col">
                {c.name}
              </th>
            ))}
          </tr>
        </thead>
        <tbody role="rowgroup">
          {rows.map((row) => (
            <tr key={rowKey(row)} role="row" onClick={() => pick(row)}>
              {columns.map((c) => (
                <td
                  key={c.name}
                  role="cell"
                  className={c.lead ? "lead" : undefined}
                  data-label={c.name}
                  title={c.title?.(row)}
                >
                  <div>{c.cell(row)}</div>
                </td>
              ))}
            </tr>
          ))}
        </tbody>
      </table>
      {!rows.length && <p className="empty">{empty}</p>}
    </div>
  );
}
export function Select({
  label,
  items,
  value,
  set,
  all = false,
  disabled,
}: {
  label: string;
  items: string[];
  value: string;
  set: (v: string) => void;
  all?: boolean;
  disabled?: boolean;
}) {
  return (
    <span className="select">
      <select
        aria-label={label}
        value={value}
        disabled={disabled}
        data-set={all && value ? "" : undefined}
        onChange={(e) => set(e.target.value)}
      >
        {all && <option value="">{label}</option>}
        {items.map((x) => (
          <option key={x}>{x}</option>
        ))}
      </select>
      <Icon name="down" />
    </span>
  );
}
/** Shown for the last ten minutes, also inside a dialog, which covers everything else. */
export function Ending({
  ends,
  extend,
}: {
  ends?: number;
  extend?: () => void;
}) {
  const [now, tick] = useState(Date.now);
  useEffect(() => {
    const timer = setInterval(() => tick(Date.now()), 10000);
    return () => clearInterval(timer);
  }, []);
  const left = ends ? (ends - now) / 60000 : 99;
  if (left > 10) return null;
  const minutes = Math.floor(left);
  return (
    <Message
      kind="warning"
      end={
        left > 0 && (
          <button type="button" onClick={extend}>
            Stay signed in
          </button>
        )
      }
    >
      {left > 0
        ? `Your sign-in ends in ${minutes > 1 ? minutes + " minutes" : minutes ? "a minute" : "less than a minute"}.`
        : "Your sign-in has ended. Copy your text before you go on."}
    </Message>
  );
}
export function age(time: number) {
  const m = Math.floor((Date.now() - time) / 60000);
  return m < 1
    ? "Just now"
    : m < 60
      ? m + "m ago"
      : m < 1440
        ? Math.floor(m / 60) + "h ago"
        : Math.floor(m / 1440) + "d ago";
}
