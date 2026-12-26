# How the page looks, and why

For people who change the page. Users do not need this.

The page has the dark BearFrame look. The bear and the name are in the sidebar, in the header on phones and on the sign-in page. An empty queue shows the bear with a ticket. Violet is the color of this app: app icon, main button, a switch that is on. It never means a status. The colors are at the top of style.css, the status shapes in icons.tsx, the logos in `public/brand` and the icon of the browser tab in `mark.svg`. [BRAND.md](../BRAND.md) says who may use the logos.

**Green, orange and red are only for real good or bad news**, and always come with a shape and a word:

| Shape | Used for |
|---|---|
| Green circle with a check | The directory is up to date, without a conflict |
| Orange triangle | Warnings: the sign-in or the certificate ends soon, too many new tickets, a key that is shown only once |
| Red octagon with a cross | Something failed or was refused: an error message, the last directory run, rights that have ended |
| White diamond | A person has to look at it: a directory change that waits for approval, a conflict |
| Empty ring | Off, not configured, no way to sign in yet |

**Everything about the work itself has no color:**

| What | How it looks |
|---|---|
| Priority | White bars and a word: Low 1, Normal 2, High 3, Urgent 4. The same as the severity in BearFrame Security |
| Open | Circle with a dot |
| In progress | Half-filled circle |
| Waiting | Clock |
| Resolved | Plain check mark. The work is done, which says nothing about the health of a system |
| Can sign in, cannot sign in | Check mark, crossed circle |
| A connection that is on | Power sign. It is the position of a switch and does not prove that the connection works |
| "Saved" and other confirmations | Plain check mark |

**Internal notes must never be mistaken for replies.** They have a lighter surface, a dashed line, a lock and a white label. While you write one, the whole box changes, and its button is white with a lock instead of violet.

The row at the bottom of the sidebar shows the other BearFrame apps. A click only says that there is no link to them.

- **Widths:** full sidebar, a narrow one with icons and counts up to 1180 px, and none on phones up to 760 px. In both smaller forms, the button at the top left opens the full sidebar as a menu, with all names, who is signed in and their role, and in API mode Password (if you can change it here) and Sign out. Choosing a page, Password or Sign out closes it. The buttons of the other apps do not, because they only show a message there. Where a table does not fit, its rows become cards with all values.
- **High contrast in Windows** keeps every outline, the selected entry and the dashed line of internal notes. On a light ground, the logo is dark blue.
- **Font:** Schibsted Grotesk in `fonts/`, two files with Latin letters. Other letters, such as most Polish ones, come from the system's font.
- **Licenses** of everything a build contains are in [public/THIRD_PARTY_NOTICES.md](../public/THIRD_PARTY_NOTICES.md), and every build delivers them. The server image copies `fonts/` and `public/` by name (backend/Dockerfile and its .dockerignore). `npm.cmd run test:api` fails if the server does not deliver them.
