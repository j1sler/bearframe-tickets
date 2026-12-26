import { useState } from "react";
import { demo } from "./adapter";
import { owners, priorities, type Ticket } from "./model";
import type { UseStore } from "./source";

const mine = owners[1],
  active = (t: Ticket) => t.state !== "Resolved";
const views: Record<string, (t: Ticket) => boolean> = {
  "All tickets": () => true,
  "My queue": (t) => active(t) && t.owner === mine,
  Open: (t) => t.state === "Open",
  Unassigned: (t) => active(t) && t.owner === owners[0],
  Urgent: (t) => active(t) && t.priority === "Urgent",
  Waiting: (t) => t.state === "Waiting",
  Resolved: (t) => !active(t),
};
const updated = (a: Ticket, b: Ticket) => b.history[0].time - a.history[0].time;
const labels = { owner: "Assignee", state: "Status", priority: "Priority" };

/** The prototype: 24 fictional tickets in this tab's memory. */
export const useDemo: UseStore = ({ page, q, filter, sort }, open) => {
  const [tickets, set] = useState(demo.load);
  const save = async (item: Ticket) =>
    set((list) => list.map((x) => (x.id === item.id ? item : x)));
  const insert = (item: Ticket) => {
    if (!tickets.includes(item)) set([item, ...tickets]);
    return item.id;
  };
  const results = views[page]
    ? tickets
        .filter(views[page])
        .filter(
          (x) =>
            (!filter.Status || filter.Status === x.state) &&
            (!filter.Assignee || filter.Assignee === x.owner) &&
            (!filter.Priority || filter.Priority === x.priority) &&
            (!filter.Type || filter.Type === x.type) &&
            [x.subject, x.id, x.requester].some((s) =>
              s.toLowerCase().includes(q.trim().toLowerCase()),
            ),
        )
        .sort(
          (a, b) =>
            (sort === "Priority"
              ? priorities.indexOf(a.priority) - priorities.indexOf(b.priority)
              : sort === "Subject"
                ? a.subject.localeCompare(b.subject)
                : sort === "Newest"
                  ? b.id.localeCompare(a.id, undefined, { numeric: true })
                  : 0) || updated(a, b),
        )
    : [];
  return {
    api: false,
    staff: true,
    me: mine,
    role: "Demo agent",
    label: "Demo · Fictional data",
    owners,
    results,
    total: results.length,
    loading: false,
    problem: "",
    dismiss: () => {},
    count: (view) => tickets.filter(views[view]).length,
    activity: tickets
      .flatMap((x) =>
        x.history.map((event) => ({ ...event, id: x.id, subject: x.subject })),
      )
      .sort((a, b) => b.time - a.time)
      .slice(0, 10),
    ticket: tickets.find((x) => x.id === open),
    modules: [],
    create: async (draft) => insert(demo.create(tickets, draft)),
    change: (t, key, value) =>
      save(
        demo.update(
          t,
          { [key]: value },
          `${labels[key]} changed from ${t[key]} to ${value}`,
        ),
      ),
    comment: (t, text, note) =>
      save(demo.update(t, {}, text, note ? "Internal note" : "Public reply")),
    simulate: (source) => insert(demo.simulate(tickets, source)),
  };
};
