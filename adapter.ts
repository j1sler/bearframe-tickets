import { seed, samples } from "./fixtures";
import { owners, type Draft, type Ticket } from "./model";
export const demo = {
  load: seed,
  create(list: Ticket[], draft: Draft, source = "Manual"): Ticket {
    return {
      ...draft,
      id: "TK-" + (Math.max(...list.map((t) => Number(t.id.slice(3)))) + 1),
      state: "Open",
      source,
      history: [
        {
          kind: "Created",
          text: "Ticket created via " + source,
          time: Date.now(),
        },
      ],
    };
  },
  simulate(list: Ticket[], source: keyof typeof samples) {
    return (
      list.find((t) => t.source === source) ??
      this.create(list, { ...samples[source], owner: owners[0] }, source)
    );
  },
  update(
    ticket: Ticket,
    patch: Partial<Pick<Ticket, "state" | "priority" | "owner">>,
    text: string,
    kind = "Activity",
  ): Ticket {
    return {
      ...ticket,
      ...patch,
      history: [{ kind, text, time: Date.now() }, ...ticket.history],
    };
  },
};
