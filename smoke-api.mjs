// The whole ticket workflow through the real screens, against its own disposable server and database.
// Needs Docker and Microsoft Edge. Your own lab (port 7463) is not touched.
import { chromium } from "playwright";
import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { mkdtempSync, readdirSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { serverImage, site } from "./smoke-tls.mjs";

const lab = mkdtempSync(join(tmpdir(), "ticketweave-smoke-")),
  port = 7473,
  here = site(port, lab),
  { url } = here,
  first = "first-synthetic-password", // From the administrator.
  password = "synthetic-smoke-password";
const docker = (...args) =>
  execFileSync("docker", args, {
    encoding: "utf8",
    env: {
      ...process.env,
      ...here.env,
      TW_LAB_DIR: lab,
      TW_PORT: String(port),
    },
    stdio: ["ignore", "pipe", process.env.SMOKE_VERBOSE ? "inherit" : "pipe"],
  });
const compose = (...args) =>
  docker(
    "compose",
    "-p",
    "ticketweave-smoke",
    "-f",
    "backend/compose.yaml",
    ...here.files,
    // Once files are named, this one has to be as well. Without it, the server takes no events.
    ...["-f", "backend/compose.override.yaml"],
    ...args,
  );

/** Waits for the server. The timer also keeps Node alive while a connection hangs during the start. */
async function started() {
  for (let i = 0; i < 90; i++) {
    if (await here.ready()) return;
    await new Promise((r) => setTimeout(r, 500));
  }
  throw new Error("The server did not become ready.");
}

let browser;
try {
  compose("build", "server");
  const adminPassword = docker(
    ...["run", "--rm", "-v", `${lab}:/lab`],
    ...["-e", "TicketWeave__LabDirectory=/lab", serverImage, "bootstrap"],
  ).match(/Password.*: (\S+)/)[1];
  here.certificate(docker);
  compose("up", "-d");
  await started();

  browser = await chromium.launch(here.launch());

  // The image is built from a list of files. If the font or the licenses are not on it, the page still works, only in
  // another font and without the texts that must come with it. So both are asked for, under the server's own policy.
  const bare = await browser.newPage(here.context);
  const delivered = await bare.goto(url);
  assert.match(
    delivered.headers()["content-security-policy"],
    /default-src 'none';.*font-src 'self';/,
  );
  const files = [];
  bare.on("response", (r) => r.url().endsWith(".woff2") && files.push(r));
  for (const weight of [400, 700])
    assert.deepEqual(
      await bare.evaluate(
        (w) =>
          document.fonts
            .load(w + " 16px 'Schibsted Grotesk'")
            .then((all) => all.map((f) => f.status + " " + f.weight), String),
        weight,
      ),
      ["loaded " + weight],
    );
  await bare.reload();
  await bare.evaluate(() => document.fonts.ready);
  assert(files.length > 0, "The font was not asked for.");
  for (const r of files) {
    assert(r.url().startsWith(url + "/assets/"), r.url());
    assert([200, 304].includes(r.status()), `${r.status()} ${r.url()}`);
    assert.equal(await r.headerValue("content-type"), "font/woff2");
  }
  // The same for the logo and the icons, before anybody has signed in: right file, right type, and the browser can draw it.
  const icon = (rel) =>
      bare
        .locator(`link[rel="${rel}"]`)
        .evaluate((x) => new URL(x.href).pathname),
    pictures = [
      ...readdirSync("public/brand").map((f) => [
        "public/brand/" + f,
        "/brand/" + f,
      ]),
      ["mark.svg", await icon("icon")],
      ["public/apple-touch-icon.png", await icon("apple-touch-icon")],
    ];
  assert(pictures.length > 10, "Files of the logo are missing here.");
  for (const [file, path] of pictures) {
    const got = await bare.evaluate(async (path) => {
      const r = await fetch(path, { cache: "no-store" }),
        img = new Image();
      img.src = path;
      await img.decode();
      return {
        status: r.status,
        type: r.headers.get("content-type"),
        sniff: r.headers.get("x-content-type-options"),
        bytes: [...new Uint8Array(await r.arrayBuffer())],
      };
    }, path);
    assert.deepEqual(
      [got.status, got.type, got.sniff],
      [200, file.endsWith(".png") ? "image/png" : "image/svg+xml", "nosniff"],
      path,
    );
    assert(readFileSync(file).equals(Buffer.from(got.bytes)), "other " + path);
  }
  assert.match(
    await bare
      .getByRole("img", { name: "BearFrame", exact: true })
      .evaluate((x) => x.decode().then(() => x.currentSrc)),
    /\/brand\/bearframe-bear-color\.svg$/,
  );
  await bare.close();
  const licenses = await here.ask({ path: "/THIRD_PARTY_NOTICES.md" });
  assert.equal(licenses.status, 200, "The license texts are missing.");
  assert.match(licenses.headers["content-type"], /^text.markdown/);
  for (const text of ["SIL OPEN FONT LICENSE", "Lucide", "Meta Platforms"])
    assert(licenses.text.includes(text), "license missing: " + text);

  const errors = [];
  /** The server allows 10 sign-ins a minute for all browsers together, and here they are one address. */
  const recent = [];
  async function turn() {
    while (recent.length >= 9 && Date.now() - recent.at(-9) < 62000)
      await new Promise((r) => setTimeout(r, 1000));
    recent.push(Date.now());
  }
  /** One person with their own cookies, as in a separate browser. */
  async function person() {
    const context = await browser.newContext({
      ...here.context,
      reducedMotion: "reduce",
      viewport: { width: 1440, height: 920 },
    });
    context.on("request", (r) => {
      if (!r.url().startsWith(url)) errors.push("external " + r.url());
    });
    return wrap(await context.newPage(), context);
  }
  function wrap(p, context) {
    p.setDefaultTimeout(8000);
    p.on("pageerror", (e) => errors.push(e.message));
    p.on("dialog", (d) => errors.push("dialog " + d.message()));
    p.on("console", (m) => {
      // Refused requests are part of the test. Everything else, such as a policy violation, is an error.
      if (
        m.type() === "error" &&
        !/status of (401|403|404|409|422)|net::ERR_FAILED/.test(m.text())
      )
        errors.push(m.text());
    });
    const label = (s) => p.getByLabel(s, { exact: true }),
      button = (s) => p.getByRole("button", { name: s, exact: true });
    return {
      p,
      label,
      button,
      again: async () => wrap(await context.newPage(), context),
      rows: p.locator("tbody tr"),
      text: (s) => p.getByText(s, { exact: true }).first(),
      entry: (s) => p.locator(".event .plain").filter({ hasText: s }).first(),
      choose: (s, v) => label(s).selectOption({ label: v }),
      nav: (s) =>
        p.locator("aside button").filter({ hasText: s }).first().click(),
      signIn: async (name, secret = password) => {
        await p.goto(url);
        await label("Username").fill(name);
        await label("Password").fill(secret);
        await turn();
        await button("Sign in").click();
      },
      /** The way in after an administrator has set the password. */
      choosePassword: async (given, next = password) => {
        await p
          .getByRole("heading", { name: "Choose your password" })
          .waitFor();
        await label("Password you were given").fill(given);
        await label("New password").fill(next);
        await label("Repeat new password").fill(next);
        await button("Save and continue").click();
        await p.locator(".profile").waitFor({ state: "attached" });
      },
      fit: async () =>
        assert(
          await p.evaluate(
            () => document.documentElement.scrollWidth <= innerWidth,
          ),
          "overflow " + p.viewportSize().width,
        ),
      shot: async (n) => {
        await p.evaluate(() => document.fonts.ready);
        await p.screenshot({
          path: "artifacts/" + n + ".png",
          mask: [p.locator("[data-secret]")],
          maskColor: "#3a4865",
        });
      },
      /** Calls the API with this person's session, past the screens. */
      api: (method, path, body) =>
        p.evaluate(
          async ([method, path, body]) => {
            const { csrfToken } = await (await fetch("/api/v1/session")).json();
            const r = await fetch("/api/v1" + path, {
              method,
              headers: {
                "X-CSRF-Token": csrfToken,
                "Content-Type": "application/json",
              },
              body: body && JSON.stringify(body),
            });
            const text = await r.text();
            return { status: r.status, body: text && JSON.parse(text) };
          },
          [method, path, body],
        ),
    };
  }

  // Accounts
  const admin = await person();
  await admin.signIn("admin", adminPassword);
  await admin.text("Administrator").waitFor();
  await admin.nav("Accounts");
  await admin.rows.first().waitFor();
  const dialog = admin.p.getByRole("dialog"),
    said = (s) => admin.p.getByRole("status").filter({ hasText: s }).waitFor();
  async function create(name, role, secret) {
    await admin.button("New account").click();
    await admin.label("Name").fill(name);
    await admin.choose("Role", role);
    await admin.label("First password").fill(secret);
    await admin.button("Create account").click();
  }
  await admin.button("New account").click();
  assert(
    await admin.label("Name").evaluate((x) => x === document.activeElement),
  );
  await admin.label("Name").fill("Zoë van Dam");
  assert.equal(await admin.label("Username").inputValue(), "zoe.van.dam");
  await admin.p.keyboard.press("Escape");
  await dialog.waitFor({ state: "detached" });
  await create("Lena Park", "Requester", "too-short");
  assert(
    await admin.label("First password").evaluate((x) => !x.validity.valid),
  );
  await admin.label("First password").fill(first);
  await admin.button("Create account").click();
  await said("Lena Park can sign in now as lena.park.");
  await dialog.waitFor({ state: "detached" });
  await create("Alex Morgan", "Agent", first);
  await said("Alex Morgan can sign in now");
  // Taken: the dialog says so and keeps what was typed.
  await create("Lena Park", "Agent", password);
  await dialog
    .getByRole("alert")
    .filter({ hasText: "exists already" })
    .waitFor();
  assert.equal(await admin.label("Name").inputValue(), "Lena Park");
  await admin.button("Cancel").click();
  for (const [username, displayName, role] of [
    ["owen.reed", "Owen Reed", "requester"],
    ["mira.chen", "Mira Chen", "agent"],
  ]) {
    const made = await admin.api("POST", "/users", {
      username,
      displayName,
      role,
      password: first,
    });
    assert.equal(made.status, 200, JSON.stringify(made.body));
  }

  // A requester signs in and asks for help.
  const lena = await person();
  await lena.p.goto(url);
  await lena.p.getByRole("heading", { name: "Sign in" }).waitFor();
  assert.equal(await lena.rows.count(), 0);
  await lena.shot("api-sign-in");
  await lena.signIn("lena.park", "not-the-right-password");
  await lena.p.getByRole("alert").waitFor();
  // Whoever was given a password gets no further before choosing an own one, also not past the screens.
  await lena.signIn("lena.park", first);
  await lena.p.getByRole("heading", { name: "Choose your password" }).waitFor();
  assert.equal((await lena.api("GET", "/tickets")).status, 403);
  assert.equal(await lena.p.locator("aside").count(), 0);
  await lena.p.reload();
  await lena.label("Password you were given").fill(first);
  await lena.label("New password").fill(first);
  await lena.label("Repeat new password").fill(first + "x");
  await lena.button("Save and continue").click();
  await lena.p.getByRole("alert").getByText("are different").waitFor();
  await lena.label("Repeat new password").fill(first);
  await lena.button("Save and continue").click();
  await lena.p.getByRole("alert").getByText("Choose a different").waitFor();
  for (const width of [1024, 390, 320, 1440]) {
    await lena.p.setViewportSize({ width, height: 920 });
    await lena.fit();
    if (width === 390) await lena.shot("api-first-password-mobile");
  }
  await lena.shot("api-first-password");
  await lena.choosePassword(first);
  await lena.p.getByRole("heading", { name: "My requests" }).waitFor();
  for (const hidden of ["My queue", "Unassigned", "Integrations"])
    assert.equal(await lena.p.locator("aside").getByText(hidden).count(), 0);
  await lena.button("New ticket").click();
  assert.equal(await lena.label("Requester").count(), 0);
  assert.equal(await lena.label("priority").count(), 0);
  await lena.label("Title").fill("VPN drops <b>often</b>");
  await lena
    .label("Description")
    .fill("Every few minutes.\n<img src=x onerror=alert(1)>");
  await lena.button("Create ticket").click();
  await lena.rows.first().waitFor();
  assert.match(await lena.rows.first().innerText(), /TK-1001.*<b>often<\/b>/s);

  // An agent finds and claims it.
  const alex = await person();
  await alex.signIn("alex.morgan", first);
  await alex.choosePassword(first);
  await alex.rows.first().waitFor();
  await alex.p.keyboard.press("/");
  await alex.label("Search tickets").fill("vpn");
  await alex.rows.first().waitFor();
  await alex.rows.first().locator("button").click();
  await alex.text("Ticket details").waitFor();
  await alex.choose("Assignee", "Alex Morgan");
  await alex.text("Assignee changed from Unassigned to Alex Morgan").waitFor();
  await alex.choose("Status", "In progress");
  await alex.text("Status changed from Open to In progress").waitFor();
  await alex.button("Internal note").click();
  await alex.label("Comment").fill("Whisper: certificate <i>expired</i>");
  await alex.button("Add note").click();
  await alex.entry("Whisper: certificate <i>expired</i>").waitFor();
  await alex.button("Public reply").click();
  await alex.label("Comment").fill("Please try again now.");
  await alex.button("Add reply").click();
  await alex.entry("Please try again now.").waitFor();
  await alex.p.waitForFunction(
    () => document.querySelector("textarea").value === "",
  );
  assert.equal(await alex.p.locator(".event.note").count(), 1);
  await alex.shot("api-detail");

  // The requester sees the public part only.
  await lena.p.reload();
  await lena.rows.first().locator("button").click();
  await lena.entry("Please try again now.").waitFor();
  assert(
    (await lena
      .text("Every few minutes.\n<img src=x onerror=alert(1)>")
      .count()) ||
      (await lena.p.locator(".plain").first().innerText()).includes(
        "<img src=x",
      ),
  );
  assert(!/whisper/i.test(await lena.p.content()));
  for (const hidden of ["Internal note", "Resolve ticket", "References"])
    assert.equal(await lena.p.getByText(hidden, { exact: true }).count(), 0);
  assert.equal(await lena.p.locator(".detail select").count(), 0);
  await lena.label("Comment").fill("Works, thank you.");
  await lena.button("Add reply").click();
  await lena.entry("Works, thank you.").waitFor();
  await lena.shot("api-requester");

  // Another requester sees nothing, also not by asking the API directly.
  const ticket = (await alex.api("GET", "/tickets")).body.items[0];
  const owen = await person();
  await owen.signIn("owen.reed", first);
  await owen.choosePassword(first);
  await owen.p.locator(".empty").waitFor();
  for (const path of ["", "/events"])
    assert.equal(
      (await owen.api("GET", `/tickets/${ticket.id}${path}`)).status,
      404,
    );
  assert.equal(
    (
      await owen.api("PATCH", `/tickets/${ticket.id}`, {
        version: 1,
        state: "resolved",
      })
    ).status,
    403,
  );
  assert.equal((await owen.api("GET", "/tickets?q=vpn")).body.total, 0);

  // Two tabs change the same ticket. The outdated one is stopped and keeps the typed text.
  const second = await alex.again();
  await second.p.goto(url);
  await second.rows.first().locator("button").click();
  await second.text("Ticket details").waitFor();
  await alex.label("Comment").fill("Half a sentence");
  await second.choose("Priority", "High");
  await second.text("Priority changed from Normal to High").waitFor();
  await alex.choose("Priority", "Low");
  await alex.p
    .getByRole("alert")
    .filter({ hasText: "Someone else changed" })
    .waitFor();
  await alex.text("Priority changed from Normal to High").waitFor();
  assert.equal(await alex.label("Priority").inputValue(), "High");
  assert.equal(await alex.label("Comment").inputValue(), "Half a sentence");
  await alex.p.getByRole("alert").getByRole("button").click();
  await second.p.close();

  // Resolve, restart the server, reopen.
  await alex.button("Resolve ticket").click();
  await alex.button("Reopen").waitFor();
  assert.deepEqual(
    await alex.label("Status").locator("option").allInnerTexts(),
    ["Open", "Resolved"],
  );
  compose("restart", "server");
  await started();
  await alex.p.reload();
  await alex.nav("Resolved");
  await alex.p.getByRole("heading", { name: "Resolved" }).waitFor();
  await alex.rows.first().locator("button").click();
  await alex.button("Reopen").click();
  await alex.text("Status changed from Resolved to Open").waitFor();
  await alex.nav("Overview");
  await alex.p.locator(".activity").first().waitFor();
  assert.match(
    await alex.p.locator(".activity").first().innerText(),
    /Resolved to Open/,
  );

  // An agent creates a ticket for someone and must choose a real person.
  await alex.nav("All tickets");
  await alex.button("New ticket").click();
  await alex.label("Title").fill("New headset");
  await alex.label("Description").fill("The old one is broken.");
  await alex.label("Requester").fill("Nobody");
  await alex.button("Create ticket").click();
  await alex.p.getByText("Choose a requester from the list.").waitFor();
  assert.equal(await alex.label("Title").inputValue(), "New headset");
  await alex.label("Requester").fill("owen");
  await alex.p.locator("#people option").first().waitFor({ state: "attached" });
  await alex.label("Requester").fill("Owen Reed (owen.reed)");
  await alex.button("Create ticket").click();
  await alex.rows.filter({ hasText: "New headset" }).waitFor();
  await alex.nav("Integrations");
  assert.equal(await alex.p.getByText("Not configured").count(), 4);
  // Endpoint, Monitor and Security have an icon of their own.
  assert.equal(await alex.p.locator("article img.app-icon").count(), 3);

  // Someone chooses their own password. The keys belong to the dialog, also "/" which otherwise starts a search.
  const other = await lena.again();
  await other.p.goto(url);
  await other.rows.first().waitFor();
  const elsewhere = await person();
  await elsewhere.signIn("lena.park");
  await elsewhere.rows.first().waitFor();
  await lena.p.goto(url);
  await lena.rows.first().waitFor();
  const own = "/own-synthetic-password/";
  await lena.button("Change password").first().click();
  const change = lena.p.getByRole("dialog");
  await lena.label("Current password").fill("not-the-right-password");
  await lena.label("New password").pressSequentially(own);
  assert.equal(await lena.label("New password").inputValue(), own);
  await lena.label("Repeat new password").fill(own + "x");
  await change.getByRole("button", { name: "Change password" }).click();
  await change.getByText("The new passwords are different.").waitFor();
  await lena.label("Repeat new password").fill(own);
  await change.getByRole("button", { name: "Change password" }).click();
  await change.getByText("The current password is wrong").waitFor();
  await lena.label("Current password").fill(password);
  await lena.shot("api-password");
  await change.getByRole("button", { name: "Change password" }).click();
  await lena.p
    .getByRole("status")
    .filter({ hasText: "Your password is changed" })
    .waitFor();
  await lena.rows.first().waitFor();
  assert.equal((await elsewhere.api("GET", "/tickets")).status, 401);
  await other.rows.first().waitFor(); // The other tab of the same browser goes on.
  await elsewhere.p.context().close();
  await other.p.close();

  // The administrator manages the account of Owen.
  assert.equal(await alex.p.locator("aside").getByText("Accounts").count(), 0);
  await admin.label("Search accounts").fill("OWEN");
  await admin.p.waitForFunction(
    () => document.querySelectorAll("tbody tr").length === 1,
  );
  await admin.rows.first().locator("button").press("Enter");
  await admin.label("Name").fill("Owen B. Reed");
  await admin.choose("Access", "Cannot sign in");
  await dialog.getByText("Saving signs Owen Reed out everywhere.").waitFor();
  await admin.button("Save").click();
  await said("Saved the account of Owen B. Reed.");
  await admin.rows.filter({ hasText: "Cannot sign in" }).waitFor();
  assert.equal((await owen.api("GET", "/tickets")).status, 401);
  await owen.signIn("owen.reed");
  await owen.p.getByRole("alert").filter({ hasText: "wrong" }).waitFor();
  await admin.rows.first().locator("button").click();
  await admin.label("Name").fill("Owen Reed");
  await admin.choose("Access", "Can sign in");
  await admin.button("Save").click();
  await admin.rows.filter({ hasText: "Can sign in" }).waitFor();
  // Even an administrator's list never shows a password, only the dialog that just made it.
  await admin.rows.first().locator("button").click();
  await admin.button("Set a new password…").click();
  await admin.button("Generate").click();
  const generated = await admin.label("New password").inputValue();
  assert.match(generated, /^([A-Za-z3-9]{5}-){3}[A-Za-z3-9]{5}$/);
  await admin.shot("api-new-password");
  await admin.button("Set password").click();
  await said("Owen Reed has a new password.");
  assert(!(await admin.p.content()).includes(generated));
  await owen.signIn("owen.reed");
  await owen.p.getByRole("alert").waitFor();
  await owen.signIn("owen.reed", generated);
  await owen.choosePassword(generated);
  await owen.rows.first().waitFor();
  (await admin.api("GET", "/people/requesters?q=owen")).body.forEach((p) =>
    assert.equal(p.displayName, "Owen Reed"),
  );

  // Two administrators: the one with the older dialog is stopped and sees the newer state.
  await admin.rows.first().locator("button").click();
  await admin.choose("Access", "Cannot sign in");
  const newer = (await admin.api("GET", "/users?q=owen")).body.items[0];
  await admin.api("PATCH", `/users/${newer.id}`, {
    version: newer.version,
    displayName: "Owen T. Reed",
  });
  await admin.button("Save").click();
  await dialog
    .getByRole("alert")
    .filter({ hasText: "Someone else changed this account" })
    .waitFor();
  await admin.button("Cancel").click();
  await admin.rows.filter({ hasText: "Owen T. Reed" }).waitFor();
  await admin.api("PATCH", `/users/${newer.id}`, {
    version: newer.version + 1,
    displayName: "Owen Reed",
  });

  // Nobody can lock themselves out here.
  await admin.label("Search accounts").fill("");
  await admin.rows.filter({ hasText: "You" }).waitFor();
  await admin.shot("api-accounts");
  await admin.rows.filter({ hasText: "You" }).locator("button").click();
  assert(await admin.label("Role").isDisabled());
  assert(await admin.label("Access").isDisabled());
  assert.equal(await admin.button("Set a new password…").count(), 0);
  await admin.label("Name").fill("Ada Admin");
  await admin.button("Save").click();
  await admin.p.locator(".profile").filter({ hasText: "Ada Admin" }).waitFor();
  for (const width of [1440, 1024, 390, 320]) {
    await admin.p.setViewportSize({ width, height: 920 });
    await admin.fit();
    if (width === 390) await admin.shot("api-accounts-mobile");
    await admin.button("New account").click();
    await admin.button("Generate").click();
    await admin.fit();
    assert(
      await dialog.evaluate((d) => d.scrollWidth <= d.clientWidth),
      "dialog overflow " + width,
    );
    if (width === 1440) await admin.shot("api-new-account");
    if (width === 390) await admin.shot("api-new-account-mobile");
    await admin.p.keyboard.press("Escape");
  }
  await admin.p.setViewportSize({ width: 1440, height: 920 });

  // More tickets than one page, at all widths.
  const owner = (await admin.api("GET", "/people/requesters?q=owen")).body[0]
    .id;
  for (let i = 0; i < 52; i++) {
    const made = await admin.api("POST", "/tickets", {
      subject: `Sample request ${i}`,
      description: "Synthetic",
      type: "request",
      category: "software",
      priority: ["urgent", "high", "normal", "low"][i % 4],
      requesterId: owner,
    });
    assert.equal(made.status, 201, JSON.stringify(made.body));
  }
  await alex.p.reload();
  await alex.p.getByRole("button", { name: "Show more · 50 of 54" }).click();
  await alex.p.waitForFunction(
    () => document.querySelectorAll("tbody tr").length === 54,
  );
  await alex.p.evaluate(() => scrollTo(0, 0));
  await alex.shot("api-queue");
  await alex.choose("Priority", "Urgent");
  await alex.p.waitForFunction(
    () => document.querySelectorAll("tbody tr").length === 13,
  );
  await alex.button("Clear filters").click();
  // A filter and the view with the same meaning lead to the same request, and the list must not get lost in between.
  await alex.choose("Status", "Open");
  await alex.text("Clear filters").waitFor();
  await alex.rows.first().waitFor();
  await alex.nav("Open");
  await alex.p.getByRole("heading", { name: "Open" }).waitFor();
  await alex.rows.first().waitFor();
  await alex.nav("All tickets");
  for (const who of [alex, lena])
    for (const width of [1440, 1024, 390, 320]) {
      await who.p.setViewportSize({ width, height: 920 });
      await who.fit();
      await who.p.reload();
      await who.rows.first().waitFor();
      await who.fit();
      await who.rows.first().locator("button").click();
      await who.text("Ticket details").waitFor();
      await who.fit();
      if (who === lena && width === 390) await who.shot("api-mobile");
    }

  // All tabs of a browser share one sign-in. The first tab has an internal note open and a half-written one.
  /** Without messages and focus events, the first tab learns of a change only from the server's refusal. */
  const isolate = (tab) =>
    tab.p.addInitScript(() => {
      window.BroadcastChannel = class {
        postMessage() {}
        close() {}
      };
      const every = window.setInterval;
      window.setInterval = (f, ms, ...rest) =>
        ms === 30000 ? 0 : every(f, ms, ...rest); // Nor from its regular look.
      const add = window.addEventListener;
      window.addEventListener = function (type, ...rest) {
        if (type !== "focus") add.call(window, type, ...rest);
      };
    });
  async function staffTab(name, view, isolated) {
    const tab = await person();
    if (isolated) await isolate(tab);
    await tab.signIn(name);
    await tab.nav(view);
    await tab.label("Search tickets").fill("vpn");
    await tab.rows.filter({ hasText: "VPN" }).first().waitFor();
    await tab.rows.filter({ hasText: "VPN" }).first().locator("button").click();
    await tab.entry("Whisper: certificate").waitFor();
    await tab.button("Internal note").click();
    await tab.label("Comment").fill("Draft of an agent");
    return tab;
  }
  async function switchTo(tab, name) {
    const other = await tab.again();
    await other.p.goto(url);
    await other.p
      .getByRole("button", { name: /^Sign (in|out)$/ })
      .first()
      .waitFor();
    if (await other.button("Sign out").isVisible())
      await other.button("Sign out").click();
    await other.p.getByRole("heading", { name: "Sign in" }).waitFor();
    await other.signIn(name);
    await other.p.getByRole("heading", { name: "My requests" }).waitFor();
    return other;
  }
  const clean = async (tab) =>
    assert(!/whisper|draft of an agent/i.test(await tab.p.content()));

  // Another person, with and without messages between the tabs.
  for (const isolated of [false, true]) {
    const tab = await staffTab("alex.morgan", "My queue", isolated);
    await switchTo(tab, "owen.reed");
    if (isolated) await tab.button("Add note").click();
    await tab.p.getByRole("heading", { name: "My requests" }).waitFor();
    await clean(tab);
    assert.match(await tab.p.locator(".profile").innerText(), /Owen Reed/);
    await tab.p.context().close();
  }

  // News about the sign-in this tab already has is no reason to throw away a draft.
  const calm = await staffTab("alex.morgan", "My queue", false);
  const same = (await calm.api("GET", "/session")).body.sessionId;
  const neighbour = await calm.again();
  await neighbour.p.goto(url);
  await neighbour.p.evaluate(
    (id) => new BroadcastChannel("ticketweave-session").postMessage(id),
    same,
  );
  await calm.p.waitForTimeout(500);
  assert.equal(await calm.label("Comment").inputValue(), "Draft of an agent");

  // A question that was overtaken by a change and then fails is asked again.
  let drop,
    seen = 0;
  const dropped = new Promise((done) => (drop = done));
  await calm.p.route("**/api/v1/session", async (route) => {
    if (++seen > 1) return route.continue();
    await dropped;
    await route.abort();
  });
  await calm.p.evaluate(() => window.dispatchEvent(new Event("focus")));
  for (let i = 0; !seen && i < 50; i++) await calm.p.waitForTimeout(50);
  await switchTo(calm, "owen.reed");
  drop();
  await calm.p.getByRole("heading", { name: "My requests" }).waitFor();
  await clean(calm);
  await calm.p.context().close();

  // The password is changed in one tab, and the question that follows fails. The other tab must not wait for it.
  const slow = await staffTab("alex.morgan", "My queue", false);
  const changer = await slow.again();
  await changer.p.goto(url);
  await changer.rows.first().waitFor();
  for (const tab of [slow, changer])
    await tab.p.route("**/api/v1/session", (route) => route.abort());
  await changer.button("Change password").first().click();
  await changer.label("Current password").fill(password);
  await changer.label("New password").fill(own);
  await changer.label("Repeat new password").fill(own);
  await changer.p
    .getByRole("dialog")
    .getByRole("button", { name: "Change password" })
    .click();
  for (const tab of [slow, changer]) {
    await tab.p.getByRole("heading", { name: "Sign in" }).waitFor();
    await clean(tab);
    await tab.p.unroute("**/api/v1/session");
    await tab.p.evaluate(() => window.dispatchEvent(new Event("focus")));
    await tab.rows.first().waitFor();
  }
  // The new cookie arrives, but the answer gets lost. Both tabs must notice the new sign-in all the same.
  await changer.p.route("**/api/v1/session/password", async (route) => {
    await route.fetch();
    await route.abort();
  });
  await changer.button("Change password").first().click();
  await changer.label("Current password").fill(own);
  await changer.label("New password").fill(own + "2");
  await changer.label("Repeat new password").fill(own + "2");
  const renewed = [slow, changer].map((tab) =>
    tab.p.waitForResponse((r) => r.url().endsWith("/api/v1/session")),
  );
  await changer.p
    .getByRole("dialog")
    .getByRole("button", { name: "Change password" })
    .click();
  await Promise.all(renewed);
  for (const tab of [slow, changer]) {
    await tab.rows.first().waitFor();
    assert.equal(await tab.p.getByRole("dialog").count(), 0);
  }
  // Back to the password that the rest of this test uses.
  await changer.p.unroute("**/api/v1/session/password");
  const back = await changer.api("POST", "/session/password", {
    currentPassword: own + "2",
    newPassword: password,
  });
  assert.equal(back.status, 200, JSON.stringify(back.body));
  await slow.p.context().close();

  // The same person, who is no longer an agent.
  const early = await person();
  await early.signIn("mira.chen", first);
  await early.choosePassword(first);
  await early.p.context().close();
  const mira = await staffTab("mira.chen", "All tickets", true);
  const miraId = (await mira.api("GET", "/session")).body.user.id;
  assert.equal(
    (
      await admin.api("PATCH", `/users/${miraId}`, {
        role: "requester",
        version: (await admin.api("GET", "/users?q=mira")).body.items[0]
          .version,
      })
    ).status,
    200,
  );
  await switchTo(mira, "mira.chen");
  await mira.button("Add note").click();
  await mira.p.getByRole("heading", { name: "My requests" }).waitFor();
  await clean(mira);
  assert.equal(await mira.p.locator("aside").getByText("My queue").count(), 0);
  await mira.p.context().close();

  // A late answer about the earlier person arrives last, and the next question fails.
  const late = await staffTab("alex.morgan", "My queue", false);
  let release,
    asked = 0;
  const held = new Promise((done) => (release = done));
  await late.p.route("**/api/v1/session", async (route) => {
    if (++asked > 1) return route.abort();
    const old = await route.fetch();
    await held;
    await route.fulfill({ response: old });
  });
  await late.p.evaluate(() => window.dispatchEvent(new Event("focus")));
  for (let i = 0; !asked && i < 50; i++) await late.p.waitForTimeout(50);
  await switchTo(late, "owen.reed");
  await clean(late); // Already gone, although nothing is known yet.
  release();
  await late.p
    .getByRole("alert")
    .filter({ hasText: "cannot be reached" })
    .waitFor();
  await clean(late);
  assert(asked < 8, "The tabs keep asking each other: " + asked);
  await late.p.unroute("**/api/v1/session");
  await late.p.evaluate(() => window.dispatchEvent(new Event("focus")));
  await late.p.getByRole("heading", { name: "My requests" }).waitFor();
  await clean(late);
  await late.p.context().close();
  const notes = (await admin.api("GET", `/tickets/${ticket.id}/events`)).body;
  assert(!notes.items.some((e) => e.body?.includes("Draft of an agent")));

  // Signing out ends the session for real.
  await alex.p.setViewportSize({ width: 1440, height: 920 });
  await alex.signIn("alex.morgan"); // The new password above ended this session as well.

  // An outage becomes a ticket. This script stands for BearFrame Monitor, and everything in the messages is made up.
  const send = async (key, event) => {
    const r = await here.ask({
      method: "POST",
      path: "/api/v1/events",
      timeout: 10000,
      headers: {
        Authorization: "Bearer " + key,
        "Content-Type": "application/json",
      },
      body: JSON.stringify(event),
    });
    return { ...r, body: JSON.parse(r.text) };
  };
  const start = Date.now();
  const outage = (id, more) => ({
    contractVersion: 1,
    eventId: `incident:${id}:opened`,
    externalReference: `incident:${id}`,
    subject: "Web shop is down <img src=x onerror=alert(1)>",
    description:
      "The check http-status failed three times.\nhttps://example.test/ <b>now</b>",
    type: "incident",
    priority: "high",
    category: "network",
    observedAt: new Date(start - 600000).toISOString(),
    assetReference: "LAB-WEB-01",
    ...more,
  });
  const over = (id) =>
    outage(id, {
      eventId: `incident:${id}:resolved`,
      subject: "Resolved: Web shop is down",
      description: "The check works again. The outage lasted 9 minutes.",
      observedAt: new Date(start - 60000).toISOString(),
    });
  assert.equal((await send("tw_made-up", outage(1))).status, 404); // Off by default.
  await admin.nav("Integrations");
  await admin.p.getByText("There is none yet.").waitFor();
  const missing = admin.p.getByText("Not configured");
  assert.equal(await missing.count(), 4);
  await admin.button("New connection").click();
  await admin.button("Create connection").click();
  await dialog.getByText("This key is shown only now.").waitFor();
  const key = await admin.label("Key").inputValue();
  assert.match(key, /^tw_[0-9a-f]{32}_[\w-]{43}$/);
  assert.equal(await admin.label("Address").inputValue(), url);
  // It does not disappear by accident.
  await admin.p.keyboard.press("Escape");
  assert(await dialog.isVisible());
  assert.equal(await dialog.getByRole("button", { name: "Cancel" }).count(), 0);
  for (const width of [1024, 390, 320, 1440]) {
    await admin.p.setViewportSize({ width, height: 920 });
    await admin.fit();
    assert(
      await dialog.evaluate((d) => d.scrollWidth <= d.clientWidth),
      "dialog overflow " + width,
    );
  }
  await admin.shot("api-connection-key");
  await admin.button("I have copied it").click();
  await dialog.waitFor({ state: "detached" });
  assert(!(await admin.p.content()).includes(key));
  await admin.p.getByText("No message yet").waitFor();
  await missing.nth(3).waitFor({ state: "detached" });

  const made = await send(key, outage(1));
  assert.deepEqual([made.status, made.body.outcome], [200, "created"]);
  assert.equal((await send(key, outage(2))).status, 200);
  const ended = await send(key, over(1));
  assert.deepEqual(
    [ended.status, ended.body.outcome, ended.body.ticketNumber],
    [200, "added", made.body.ticketNumber],
  );
  // The path in the answer leads to the ticket, also for someone who has to sign in first.
  for (const who of [alex, await person()]) {
    await who.p.goto(url + made.body.ticketPath);
    if (who !== alex) {
      await who.label("Username").fill("alex.morgan");
      await who.label("Password").fill(password);
      await turn();
      await who.button("Sign in").click();
    }
    await who.text("Ticket details").waitFor();
    await who.text(made.body.ticketNumber).waitFor();
    assert.equal(new URL(who.p.url()).search, "");
    if (who !== alex) await who.p.context().close();
  }
  await alex.p
    .getByRole("heading", {
      name: "Web shop is down <img src=x onerror=alert(1)>",
    })
    .waitFor();
  await alex.entry("The outage lasted 9 minutes.").waitFor();
  assert.equal(await alex.label("Status").inputValue(), "Open"); // A person closes it.
  await alex.p
    .getByText(/^From BearFrame Monitor · incident:1 · LAB-WEB-01 · last/)
    .waitFor();
  assert.equal(
    await alex.p.locator('main a, main img:not([src^="/brand/"])').count(),
    0,
  );
  await alex.shot("api-monitor-ticket");
  // For a requester it is a ticket like any other that is not theirs.
  await lena.p.goto(url + made.body.ticketPath);
  await lena.p
    .getByRole("alert")
    .filter({ hasText: "Ticket not found." })
    .waitFor();
  assert(!/web shop|bearframe monitor/i.test(await lena.p.content()));
  assert.equal((await lena.api("GET", "/connections")).status, 403);
  assert.equal((await alex.api("GET", "/connections")).status, 403);
  // A signed-in person cannot take the place of the program.
  assert.equal((await admin.api("POST", "/events", outage(9))).status, 401);

  // Off, on, and a new key.
  await admin.button("Turn off").click();
  await said("BearFrame Monitor is turned off.");
  const refused = await send(key, outage(1));
  assert.deepEqual([refused.status, refused.body.code], [401, "key_invalid"]);
  await admin.button("Turn on").click();
  await said("BearFrame Monitor is turned on.");
  assert.equal((await send(key, outage(1))).body.outcome, "repeated");
  await admin.button("New key…").click();
  await admin.button("Make a new key").click();
  await dialog.getByText("This key is shown only now.").waitFor();
  const newKey = await admin.label("Key").inputValue();
  await admin.button("I have copied it").click();
  assert.equal((await send(key, outage(1))).status, 401);

  // More outages than tickets are allowed in an hour. Everyone on the staff can see that.
  let limited;
  for (let i = 3; !limited && i < 40; i++) {
    const r = await send(newKey, outage(i));
    if (r.status !== 200) limited = { i, ...r };
  }
  assert.deepEqual(
    [limited.i, limited.status, limited.body.code],
    [31, 429, "ticket_limit"],
  );
  assert(+limited.headers["retry-after"] > 3000);
  assert.equal((await send(newKey, over(2))).status, 200); // News about known ones goes on.
  const crowded = "BearFrame Monitor has made too many new tickets";
  for (const who of [alex, admin]) {
    await who.p.goto(url);
    await who.p.getByRole("status").filter({ hasText: crowded }).waitFor();
    await who.nav("Integrations");
    await who.p
      .getByText("The limit of new tickets was last reached")
      .waitFor();
  }
  assert.equal(await alex.button("New connection").count(), 0);
  await lena.p.goto(url);
  await lena.rows.first().waitFor();
  assert.equal(await lena.p.getByText(crowded).count(), 0);
  for (const width of [1024, 390, 320, 1440]) {
    await admin.p.setViewportSize({ width, height: 920 });
    await admin.fit();
    if (width === 390) await admin.shot("api-connections-mobile");
  }
  await admin.shot("api-connections");

  // Gone for good, and its tickets stay.
  await admin.button("Retire…").click();
  await admin.button("Retire connection").click();
  await said("BearFrame Monitor is retired. Its tickets are still here.");
  assert.equal((await send(newKey, outage(1))).status, 404);
  assert.equal(
    (await alex.api("GET", "/tickets?q=BearFrame%20Monitor")).body.total,
    30,
  );
  await alex.nav("All tickets");

  // If signing out fails, the message is in sight: not behind the menu, and not above a page that was scrolled meanwhile.
  for (const [width, menu] of [
    [1440, false],
    [1024, false],
    [1024, true],
    [390, true],
    [320, true],
  ]) {
    const at = `${width}${menu ? " with the menu" : ""}`;
    await alex.p.setViewportSize({ width, height: 920 });
    let answer;
    const scrolled = new Promise((done) => (answer = done));
    await alex.p.route(
      "**/api/v1/session",
      async (r) => {
        await scrolled;
        await r.fulfill({ status: 500 });
      },
      { times: 1 },
    );
    if (menu) await alex.label("Menu").click();
    await alex.button("Sign out").click();
    await alex.p.waitForTimeout(200); // The menu closes and scrolls to the top itself.
    await alex.p.evaluate(() => window.scrollTo(0, document.body.scrollHeight));
    assert((await alex.p.evaluate(() => scrollY)) > 200, "not scrolled: " + at);
    answer();
    const message = alex.p
      .getByRole("alert")
      .filter({ hasText: "Something went wrong" });
    await message.waitFor();
    await alex.p.waitForTimeout(200);
    const box = await message.boundingBox();
    assert(box.y >= 0 && box.y + box.height <= 920, "out of sight: " + at);
    assert.equal(await alex.p.locator("main[inert], aside.visible").count(), 0);
    // The browser reports the failure as well.
    assert.match(errors.pop(), /500/);
    await alex.button("Dismiss message").click();
  }
  await alex.p.setViewportSize({ width: 1024, height: 920 });
  await alex.button("Sign out").click();
  await alex.p.getByRole("heading", { name: "Sign in" }).waitFor();
  assert.equal((await alex.api("GET", "/tickets")).status, 401);
  await alex.p.setViewportSize({ width: 320, height: 640 });
  await alex.fit();

  const logs = compose("logs", "--no-color");
  // Only the name of a secret may appear in a message, never the secret.
  const secrets = {
    password,
    first,
    adminPassword,
    own,
    generated,
    key,
    newKey,
    note: "Whisper",
    text: "certificate",
  };
  for (const [name, secret] of Object.entries(secrets))
    assert(!logs.includes(secret), "found in the logs: " + name);
  assert.deepEqual(errors, []);
  console.log(
    "PASS: font, logo, icons and licenses, accounts, passwords, sign-in, create, claim, note, reply, conflict, resolve, restart, reopen, isolation, paging, 4 widths, change of person and role between tabs, late answers, an outage of Monitor with its end, key, limit and link, sign-out, clean logs, no external requests",
  );
} catch (e) {
  if (process.env.SMOKE_VERBOSE)
    console.error(compose("logs", "--no-color", "--tail", "60"));
  for (const page of browser?.contexts().flatMap((c) => c.pages()) ?? [])
    if (process.env.SMOKE_SHOTS)
      await page.screenshot({
        mask: [page.locator("[data-secret], [type=password]")],
        path: join(process.env.SMOKE_SHOTS, `failure-${Date.now()}.png`),
      });
  throw e;
} finally {
  await browser?.close();
  try {
    compose("down", "--volumes");
  } finally {
    rmSync(lab, { recursive: true, force: true });
  }
}
