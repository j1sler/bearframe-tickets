import type { ReactNode } from "react";

/** Interface icons, unchanged from Lucide (ISC). They are lines in the color of the text and never state a health status. */
const icons = {
  ticket: (
    <path d="M2 9a3 3 0 0 1 0 6v2a2 2 0 0 0 2 2h16a2 2 0 0 0 2-2v-2a3 3 0 0 1 0-6V7a2 2 0 0 0-2-2H4a2 2 0 0 0-2 2ZM13 5v2M13 17v2M13 11v2" />
  ),
  grid: (
    <>
      <rect width="7" height="9" x="3" y="3" rx="1" />
      <rect width="7" height="5" x="14" y="3" rx="1" />
      <rect width="7" height="9" x="14" y="12" rx="1" />
      <rect width="7" height="5" x="3" y="16" rx="1" />
    </>
  ),
  user: (
    <>
      <path d="M19 21v-2a4 4 0 0 0-4-4H9a4 4 0 0 0-4 4v2" />
      <circle cx="12" cy="7" r="4" />
    </>
  ),
  users: (
    <>
      <path d="M16 21v-2a4 4 0 0 0-4-4H6a4 4 0 0 0-4 4v2M16 3.128a4 4 0 0 1 0 7.744M22 21v-2a4 4 0 0 0-3-3.87" />
      <circle cx="9" cy="7" r="4" />
    </>
  ),
  key: (
    <>
      <path d="M2.586 17.414A2 2 0 0 0 2 18.828V21a1 1 0 0 0 1 1h3a1 1 0 0 0 1-1v-1a1 1 0 0 1 1-1h1a1 1 0 0 0 1-1v-1a1 1 0 0 1 1-1h.172a2 2 0 0 0 1.414-.586l.814-.814a6.5 6.5 0 1 0-4-4z" />
      <circle cx="16.5" cy="7.5" r=".5" fill="currentColor" />
    </>
  ),
  inbox: (
    <path d="M22 12H16L14 15H10L8 12H2M5.45 5.11 2 12v6a2 2 0 0 0 2 2h16a2 2 0 0 0 2-2v-6l-3.45-6.89A2 2 0 0 0 16.76 4H7.24a2 2 0 0 0-1.79 1.11" />
  ),
  urgent: <path d="M5 21v-6M12 21V9M19 21V3" />,
  open: (
    <>
      <circle cx="12" cy="12" r="1" />
      <circle cx="12" cy="12" r="10" />
    </>
  ),
  progress: (
    <>
      <circle cx="12" cy="12" r="10" />
      <path d="M12 18a6 6 0 0 0 0-12z" fill="currentColor" />
    </>
  ),
  clock: (
    <>
      <circle cx="12" cy="12" r="10" />
      <path d="M12 6v6l4 2" />
    </>
  ),
  done: <path d="M20 6 9 17l-5-5" />,
  no: (
    <>
      <circle cx="12" cy="12" r="10" />
      <path d="M4.929 4.929 19.07 19.071" />
    </>
  ),
  power: <path d="M12 2v10M18.4 6.6a9 9 0 1 1-12.77.04" />,
  plug: (
    <path d="M12 22v-5M15 8V2M17 8a1 1 0 0 1 1 1v4a4 4 0 0 1-4 4h-4a4 4 0 0 1-4-4V9a1 1 0 0 1 1-1zM9 8V2" />
  ),
  plus: <path d="M5 12h14M12 5v14" />,
  search: (
    <>
      <path d="m21 21-4.34-4.34" />
      <circle cx="11" cy="11" r="8" />
    </>
  ),
  flask: (
    <path d="M14 2v6a2 2 0 0 0 .245.96l5.51 10.08A2 2 0 0 1 18 22H6a2 2 0 0 1-1.755-2.96l5.51-10.08A2 2 0 0 0 10 8V2M6.453 15h11.094M8.5 2h7" />
  ),
  arrow: <path d="m9 18 6-6-6-6" />,
  down: <path d="m6 9 6 6 6-6" />,
  back: <path d="m12 19-7-7 7-7M19 12H5" />,
  close: <path d="M18 6 6 18M6 6l12 12" />,
  menu: <path d="M4 5h16M4 12h16M4 19h16" />,
  sort: <path d="m21 16-4 4-4-4M17 20V4M3 8l4-4 4 4M7 4v16" />,
  out: (
    <path d="m16 17 5-5-5-5M21 12H9M9 21H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h4" />
  ),
  lock: (
    <>
      <rect width="18" height="11" x="3" y="11" rx="2" ry="2" />
      <path d="M7 11V7a5 5 0 0 1 10 0v4" />
    </>
  ),
  reply: (
    <path d="M22 17a2 2 0 0 1-2 2H6.828a2 2 0 0 0-1.414.586l-2.202 2.202A.71.71 0 0 1 2 21.286V5a2 2 0 0 1 2-2h16a2 2 0 0 1 2 2z" />
  ),
  change: (
    <path d="M3 12a9 9 0 0 1 9-9 9.75 9.75 0 0 1 6.74 2.74L21 8M21 3v5h-5M21 12a9 9 0 0 1-9 9 9.75 9.75 0 0 1-6.74-2.74L3 16M8 16H3v5" />
  ),
  tree: (
    <path d="M20 10a1 1 0 0 0 1-1V6a1 1 0 0 0-1-1h-2.5a1 1 0 0 1-.8-.4l-.9-1.2A1 1 0 0 0 15 3h-2a1 1 0 0 0-1 1v5a1 1 0 0 0 1 1ZM20 21a1 1 0 0 0 1-1v-3a1 1 0 0 0-1-1h-2.9a1 1 0 0 1-.88-.55l-.42-.85a1 1 0 0 0-.92-.6H13a1 1 0 0 0-1 1v5a1 1 0 0 0 1 1ZM3 5a2 2 0 0 0 2 2h3M3 3v13a2 2 0 0 0 2 2h3" />
  ),
} satisfies Record<string, ReactNode>;
export type IconName = keyof typeof icons;
export const Icon = ({ name }: { name: IconName }) => (
  <svg
    className="icon"
    aria-hidden="true"
    viewBox="0 0 24 24"
    fill="none"
    stroke="currentColor"
    strokeWidth="1.75"
    strokeLinecap="round"
    strokeLinejoin="round"
  >
    {icons[name]}
  </svg>
);

/**
 * Real news about health, the same in all BearFrame apps. Each has a shape of its own and always stands next to a word.
 * The white diamond waits for a person. The empty ring stands for off and not set up. The state and the priority of a
 * ticket are neither, so they never use these. The cut-out part has the color of what is behind it, which --bg holds.
 */
const marks = {
  healthy: (
    <>
      <circle cx="10" cy="10" r="9" fill="var(--healthy)" />
      <path d="m5.8 10.3 2.9 2.9 5.5-6" strokeWidth="2.4" />
    </>
  ),
  warning: (
    <>
      <path d="M10 1.2 19.6 18.4H.4Z" fill="var(--warning)" />
      <path d="M10 7v5.4M10 13.8v2.4" strokeWidth="2.3" />
    </>
  ),
  critical: (
    <>
      <path
        d="M6.3 1h7.4L19 6.3v7.4L13.7 19H6.3L1 13.7V6.3Z"
        fill="var(--critical)"
      />
      <path d="m6.7 6.7 6.6 6.6m0-6.6-6.6 6.6" strokeWidth="2.4" />
    </>
  ),
  review: (
    <>
      <path d="M10 .2 19.8 10 10 19.8.2 10Z" fill="var(--text)" />
      <path d="M5.3 10h2.3M8.85 10h2.3M12.4 10h2.3" strokeWidth="2.3" />
    </>
  ),
  off: <circle cx="10" cy="10" r="7.5" stroke="var(--dim)" strokeWidth="2" />,
};
export type MarkName = keyof typeof marks;
export const Mark = ({ name }: { name: MarkName }) => (
  <svg
    className="mark"
    aria-hidden="true"
    viewBox="0 0 20 20"
    fill="none"
    stroke="var(--bg)"
  >
    {marks[name]}
  </svg>
);

/** The supplied BearFrame module marks. Nearby text names the module. */
const apps = {
  Endpoint: "/brand/endpoint-mark.svg",
  Tickets: "/brand/tickets-mark.svg",
  Monitor: "/brand/monitor-mark.svg",
  Security: "/brand/security-mark.svg",
  Remote: "/brand/remote-mark.svg",
} as const;
export type AppName = keyof typeof apps;
export const otherApps = ["Endpoint", "Monitor", "Security", "Remote"] as const;
export const AppIcon = ({ name }: { name: AppName }) => (
  <img className="app-icon" src={apps[name]} alt="" />
);
