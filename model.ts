export const owners = [
    "Unassigned",
    "Alex Morgan",
    "Mira Chen",
    "Theo Brooks",
    "Sam Vale",
  ],
  states = ["Open", "In progress", "Waiting", "Resolved"],
  priorities = ["Urgent", "High", "Normal", "Low"],
  types = ["Incident", "Request"],
  categories = ["Network", "Hardware", "Access", "Software", "Workplace"];
export type Draft = {
  subject: string;
  description: string;
  requester: string;
  type: string;
  priority: string;
  owner: string;
  category: string;
};
export type Entry = {
  kind: string;
  text: string;
  time: number;
  /** API mode: who did it, and whether only staff can see it. */
  by?: string;
  internal?: boolean;
};
export type Ticket = Draft & {
  id: string;
  state: string;
  source: string;
  device?: string;
  history: Entry[];
  /** API mode: statuses the server accepts next, and names from other systems as plain text. */
  next?: string[];
  links?: string[];
};
export type Links = { Endpoint: boolean; Monitor: boolean; Remote: boolean };
export const initialLinks: Links = {
  Endpoint: false,
  Monitor: false,
  Remote: false,
};
