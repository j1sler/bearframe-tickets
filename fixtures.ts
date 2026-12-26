import {
  owners,
  states,
  priorities,
  types,
  categories,
  type Ticket,
} from "./model";
const rows = [
  "VPN disconnects every few minutes|The tunnel drops during video calls on the guest network.|00000",
  "New laptop for design team|Please prepare a workstation with a drawing tablet by Friday.|12121",
  "Shared drive access denied|The studio folder stopped appearing after a team transfer.|21210",
  "Meeting room display flickers|The wall display cuts out when the dock is connected.|11430",
  "Add calendar permissions|Please grant scheduling access for the training room.|02211",
  "Printer queue stuck on floor 3|Jobs stay pending even after restarting the printer.|31140",
  "Email search returns no results|Search stopped indexing new messages yesterday.|13310",
  "Wi-Fi unavailable in east wing|All three meeting rooms have lost wireless coverage.|00020",
  "Replace damaged keyboard|Several keys no longer register consistently.|23111",
  "Install vector drawing tools|A new designer needs the illustration suite.|32331",
  "Cannot open project archive|The archive reports missing permissions.|01200",
  "Audio delay in conference calls|Incoming audio trails video by two seconds.|12420",
  "Dock fails to detect monitors|Both displays stay dark after waking the laptop.|21110",
  "Guest network for workshop|We need temporary wireless coverage for the studio.|02041",
  "Spreadsheet crashes on export|Exporting a large workbook closes the editor.|31320",
  "Restore deleted planning folder|Please recover the planning folder from yesterday.|12211",
  "Badge reader offline|The north entrance reader is showing a fault.|00400",
  "Order ergonomic mouse|Please supply a left-handed pointing device.|03131",
  "Slow downloads in training lab|Transfers slow down after several minutes.|22010",
  "Update team distribution list|Please add the new research group.|32241",
  "Camera missing after update|The camera is missing in every meeting app.|11130",
  "Reserve loaner tablet|A tablet is needed for the exhibition next week.|02101",
  "Time tracking app freezes|The weekly summary becomes unresponsive.|21320",
  "Relocate desk phone|Please move the handset to the south studio.|33411",
];
const people = [
  "Lena Park",
  "Owen Reed",
  "Iris Bell",
  "Finn Wells",
  "June Cole",
  "Robin Hart",
  "Nina Fox",
  "Eli Hayes",
  "Mae Westin",
  "Jules Kim",
  "Ari Moss",
  "Kit Lane",
  "Eva Lake",
];
export function seed(): Ticket[] {
  return rows.map((row, i) => {
    const [subject, description, code] = row.split("|"),
      [s, p, c, a, t] = code.split("").map(Number);
    const time = Date.now() - 60000 * (2 + i * 4 + i * i * 3),
      owner = owners[a],
      state = states[s],
      source = i % 3 ? "Manual" : "Portal"; // The same as in the sample data of the server.
    return {
      id: "TK-" + (1048 - i),
      subject,
      description,
      requester: people[i % people.length],
      type: types[t],
      category: categories[c],
      priority: priorities[p],
      owner,
      state,
      source,
      device: i % 3 === 0 ? "LAB-" + (420 + i) : undefined,
      history: [
        {
          kind: "Activity",
          text: a
            ? "Assigned to " + owner + " · " + state
            : "Added to the helpdesk queue",
          time,
        },
        {
          kind: "Created",
          text: "Ticket created via " + source,
          time: time - 1800000,
        },
      ],
    };
  });
}
export const samples = {
  Monitor: {
    subject: "Storage volume above 95% capacity",
    description: "Alert M-42 · Free space remained below 5% for ten minutes.",
    requester: "Lab monitor",
    type: "Incident",
    priority: "Urgent",
    category: "Hardware",
    device: "LAB-042",
  },
  "Software Center": {
    subject: "Request for Orbit Sketch",
    description: "Request S-17 · Illustration tool for the design lab.",
    requester: "Iris Bell",
    type: "Request",
    priority: "Normal",
    category: "Software",
    device: "LAB-017",
  },
};
