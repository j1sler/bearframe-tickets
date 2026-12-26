// The Microsoft sign-in in a real browser, with the real server in its container and a throwaway sign-in server instead of
// Microsoft. Needs Docker and Microsoft Edge. Your own lab (port 7463) is not touched, and nothing here reaches Microsoft.
import { chromium } from "playwright";
import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { randomBytes } from "node:crypto";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { serverImage, site } from "./smoke-tls.mjs";

const lab = mkdtempSync(join(tmpdir(), "ticketweave-entra-")),
  port = 7476,
  here = site(port, lab),
  { url } = here,
  elsewhere = "http://signin.lab.example:7475";
const env = {
  ...process.env,
  ...here.env,
  TW_URL: url,
  TW_LAB_DIR: lab,
  TW_PORT: String(port),
  MSYS_NO_PATHCONV: "1",
};
const docker = (...args) =>
  execFileSync("docker", args, {
    encoding: "utf8",
    env,
    maxBuffer: 1 << 26,
    stdio: ["ignore", "pipe", process.env.SMOKE_VERBOSE ? "inherit" : "pipe"],
  });
const compose = (...args) =>
  docker(
    ...["compose", "-p", "ticketweave-entra", "-f", "backend/compose.yaml"],
    ...here.files,
    ...["-f", "backend/compose.entra-test.yaml", ...args],
  );
const sql = (query) =>
  compose(
    ...["exec", "-T", "db", "psql", "-U", "tw_owner", "-d", "ticketweave"],
    ...["-v", "ON_ERROR_STOP=1", "-Atc", query],
  ).trim();

let browser;
try {
  compose("build", "server");
  const adminPassword = docker(
    ...["run", "--rm", "-v", `${lab}:/lab`],
    ...["-e", "TicketWeave__LabDirectory=/lab"],
    ...[serverImage, "bootstrap"],
  ).match(/Password.*: (\S+)/)[1];
  const clientSecret = randomBytes(24).toString("hex");
  writeFileSync(join(lab, "entra-client.secret"), clientSecret);
  here.certificate(docker);
  compose("up", "-d", "--wait", "door");

  // What the directory connector would have made. That part is tested by smoke-directory.mjs.
  sql(`
    WITH lena AS (INSERT INTO users (id, user_name, normalized_user_name, display_name, role, source, disabled, directory_blocked, is_service, security_stamp, created_at,
        email_confirmed, phone_number_confirmed, two_factor_enabled, lockout_enabled, access_failed_count)
      VALUES (gen_random_uuid(), 'lena.park', 'LENA.PARK', 'Lena Park (Sales)', 'Requester', 'Directory', false, false, false, 'x', now(), false, false, false, true, 0) RETURNING id)
    INSERT INTO external_identities (id, provider, subject, security_id, user_id) SELECT gen_random_uuid(), 'ActiveDirectory', gen_random_uuid()::text, 'S-1-5-21-1-2-3-1001', id FROM lena;
    UPDATE server_state SET last_directory_run_at = now(), directory_domain = 'S-1-5-21-1-2-3';
  `);

  browser = await chromium.launch(
    here.launch("MAP signin.lab.example 127.0.0.1"),
  );
  const context = await browser.newContext({
    ...here.context,
    reducedMotion: "reduce",
    viewport: { width: 1440, height: 920 },
  });
  const p = await context.newPage(),
    errors = [],
    strangers = [];
  p.setDefaultTimeout(8000);
  context.on("request", (r) => {
    if (!r.url().startsWith(url) && !r.url().startsWith(elsewhere))
      strangers.push(r.url());
  });
  p.on("pageerror", (e) => errors.push(e.message));
  p.on(
    "console",
    (m) =>
      m.type() === "error" &&
      !/net::ERR_FAILED/.test(m.text()) && // Lost on purpose.
      !m.location().url.startsWith(elsewhere) && // The test server has no icon.
      errors.push(m.text() + " " + m.location().url),
  );
  const button = (s, on = p) =>
    on.getByRole("button", { name: s, exact: true });
  const shot = (n) => p.screenshot({ path: `artifacts/${n}.png` });
  const fit = async (widths, name) => {
    for (const width of widths) {
      await p.setViewportSize({ width, height: 920 });
      assert(
        await p.evaluate(
          () => document.documentElement.scrollWidth <= innerWidth,
        ),
        "overflow " + width,
      );
      if (width === 390) await shot(name + "-mobile");
    }
    await p.setViewportSize({ width: 1440, height: 920 });
  };
  const microsoft = async (who) => {
    await button("Sign in with Microsoft").click();
    await p.getByRole("link", { name: who }).click();
    await p.waitForURL(url + "/");
  };
  const cookie = async () =>
    (await context.cookies(url)).find((c) => c.name === here.cookie);

  await p.goto(url);
  await p.getByText("Leads to a test server").waitFor();
  await shot("api-microsoft-signin");
  await fit([1024, 390, 320], "api-microsoft-signin");

  // Everyone who must not get in, with a reason they can do something about.
  for (const [who, reason] of [
    ["Cancel", "was cancelled"],
    ["Gale Norole", "has no access to this app"],
    ["Una Known", "not in the directory groups"],
  ]) {
    await microsoft(who);
    await p.getByRole("alert").filter({ hasText: reason }).waitFor();
    assert.equal(await cookie(), undefined);
  }
  await p.reload();
  assert.equal(await p.getByRole("alert").count(), 0); // The reason does not come back.

  // Someone only Microsoft knows.
  await microsoft("Alex Morgan");
  await button("New ticket").waitFor();
  const first = await cookie();
  assert.deepEqual([first.sameSite, first.httpOnly], ["Strict", true]);
  assert.equal(await button("Change password").count(), 0);
  assert.equal((await context.cookies(url)).length, 2); // The other one is the CSRF token.
  await button("New ticket").click();
  await p.getByLabel("Title").fill("Badge reader is dark");
  await p.getByLabel("Description").fill("Since this morning.");
  await p.getByLabel("Requester").fill("lena");
  const name = p.locator("datalist option").first();
  await name.waitFor({ state: "attached" });
  await p.getByLabel("Requester").fill(await name.getAttribute("value"));

  // Ten minutes before the end, in the middle of typing.
  const soon = () => {
    sql(
      "UPDATE sessions SET expires_at = now() + interval '9 minutes' WHERE revoked_at IS NULL",
    );
    return p.evaluate(() => window.dispatchEvent(new Event("focus")));
  };
  const small = async (from) => {
    const [popup] = await Promise.all([
      context.waitForEvent("page"),
      button("Stay signed in", from).click(),
    ]);
    popup.setDefaultTimeout(8000);
    return popup;
  };
  await soon();
  const dialog = p.getByRole("dialog");
  await dialog.getByText(/ends in \d+ minutes/).waitFor();
  await shot("api-microsoft-ending-dialog");
  let popup = await small(dialog);
  // Still signed in there, so nothing is asked and the window goes away by itself, or says that it can be closed.
  const closed = await Promise.race([
    popup.waitForEvent("close").then(() => true),
    popup
      .getByText("You can close this window")
      .waitFor()
      .then(
        () => false,
        () => true,
      ),
  ]);
  await dialog.getByText(/ends in/).waitFor({ state: "detached" });
  if (!closed) {
    await popup.waitForTimeout(500).catch(() => {}); // It can close meanwhile.
    console.log("window closed by itself: " + popup.isClosed());
    if (!popup.isClosed()) {
      await popup.screenshot({ path: "artifacts/api-microsoft-extended.png" });
      await popup.close();
    }
  }
  assert.equal((await cookie()).value, first.value);
  assert.equal(
    await p.getByLabel("Title").inputValue(),
    "Badge reader is dark",
  );
  await button("Create ticket").click();
  await p.getByRole("button", { name: "Badge reader is dark" }).click();

  // A different person in the small window changes nothing here.
  const reply = p.getByLabel("Comment");
  await reply.fill("Half a sentence");
  await soon();
  await p.getByText(/ends in \d+ minutes/).waitFor();
  await shot("api-microsoft-ending");
  await fit([1024, 390, 320], "api-microsoft-ending");
  await context.clearCookies({ domain: "signin.lab.example" });
  popup = await small(p.getByRole("main"));
  await popup.getByRole("link", { name: "Lena Park" }).click();
  await popup.getByRole("alert").getByText("different account").waitFor();
  await popup.setViewportSize({ width: 520, height: 680 });
  await popup.screenshot({ path: "artifacts/api-microsoft-not-extended.png" });
  await popup.close();
  await p.getByText(/ends in \d+ minutes/).waitFor();
  assert.equal(await reply.inputValue(), "Half a sentence");
  // Closed by hand halfway: also nothing.
  await context.clearCookies({ domain: "signin.lab.example" });
  popup = await small(p.getByRole("main"));
  await popup.getByRole("link", { name: "Alex Morgan" }).waitFor();
  await popup.close();
  assert.equal(await reply.inputValue(), "Half a sentence");

  // Another tab shows someone else's data when a sign-in with Microsoft comes back. It must not stay there.
  await button("Sign out").click();
  await button("Sign in with Microsoft").click();
  await p.getByRole("link", { name: "Alex Morgan" }).waitFor();
  const second = await context.newPage();
  second.setDefaultTimeout(8000);
  await second.goto(url);
  await second.getByLabel("Username").fill("admin");
  await second.getByLabel("Password").fill(adminPassword);
  await button("Sign in", second).click();
  await button("Accounts", second).click();
  await second.getByText("lena.park · Directory").waitFor();
  await p.getByRole("link", { name: "Alex Morgan" }).click();
  await second
    .locator(".profile")
    .getByText("Alex Morgan")
    .waitFor({ timeout: 4000 });
  assert.equal(await button("Accounts", second).count(), 0);

  // The same once more, but the tab that comes back cannot ask who is signed in. The other one must not depend on it.
  await button("Sign out").click();
  await button("Sign in with Microsoft").click();
  await p.getByRole("link", { name: "Lena Park" }).waitFor();
  await second.getByLabel("Username").fill("admin");
  await second.getByLabel("Password").fill(adminPassword);
  await button("Sign in", second).click();
  await button("Accounts", second).waitFor();
  await p.route("**/api/v1/session", (r) => r.abort());
  await p.getByRole("link", { name: "Lena Park" }).click();
  await second
    .getByRole("heading", { name: /My requests/ })
    .waitFor({ timeout: 4000 });
  await p.getByRole("alert").getByText("cannot be reached").waitFor();
  await p.unroute("**/api/v1/session");
  // A link from anywhere that only looks like a return does not cost anyone their text.
  await second.getByRole("button", { name: "Badge reader is dark" }).click();
  await second.getByLabel("Comment").fill("Still here");
  await p.goto(url + "/?signin=done");
  await p.getByRole("heading", { name: /My requests/ }).waitFor();
  await second.waitForTimeout(500);
  assert.equal(await second.getByLabel("Comment").inputValue(), "Still here");
  await second.close();

  // Over: the page empties itself, and the next one says where one is still signed in.
  await button("Sign out").click();
  await p.getByText("but not at Microsoft").waitFor();
  await shot("api-microsoft-signed-out");
  await p.goto(url + "/?signin=<img src=x>");
  await p.getByRole("alert").getByText("did not work").waitFor();
  assert.equal(p.url(), url + "/");

  // Someone the directory knows gets that account, with the ticket that is already there.
  await microsoft("Lena Park");
  await p.getByRole("heading", { name: /My requests/ }).waitFor();
  await p.getByText("Lena Park (Sales)").first().waitFor();
  await p.getByRole("button", { name: "Badge reader is dark" }).waitFor();
  assert.equal(
    sql("SELECT count(*) FROM users WHERE NOT is_service"),
    "3", // Administrator, Alex, Lena.
  );
  // Blocked while signed in.
  sql(
    "UPDATE users SET directory_blocked = true WHERE user_name = 'lena.park'",
  );
  await p.reload();
  await microsoft("Lena Park");
  await p.getByRole("alert").getByText("blocked here").waitFor();

  // Accounts here still work, and show where the others come from.
  await p.getByLabel("Username").fill("admin");
  await p.getByLabel("Password").fill(adminPassword);
  await button("Sign in").click();
  await button("Change password").waitFor();
  assert.equal(await p.getByText(/ends in/).count(), 0);
  await button("Accounts").click();
  await p.getByText("alex.morgan@lab.example · Microsoft").waitFor();
  await p.getByText("Blocked in directory").waitFor();
  await shot("api-microsoft-accounts");
  await fit([1024, 390, 320], "api-microsoft-accounts");
  await p.getByRole("button", { name: "Alex Morgan" }).click();
  await p.getByText("come from Microsoft and are updated").waitFor();
  assert(await p.getByLabel("Role", { exact: true }).isDisabled());
  assert.equal(await button("Set a new password…").count(), 0);
  await shot("api-microsoft-account");

  assert.deepEqual(
    errors.filter((e) => !/status of 401/.test(e)),
    [],
  );
  assert.deepEqual(strangers, []);
  // Also with this file added, the server has no network that leads outside.
  const server = compose("ps", "-q", "server").trim();
  const networks = Object.keys(
    JSON.parse(docker("inspect", server))[0].NetworkSettings.Networks,
  );
  assert.equal(networks.length, 3);
  for (const network of networks)
    assert.equal(
      JSON.parse(docker("network", "inspect", network))[0].Internal,
      true,
      network,
    );
  const logs = compose("logs", "--no-color", "server");
  for (const [what, value] of Object.entries({
    adminPassword,
    clientSecret,
    token: "eyJ",
    name: "Alex",
    username: "lena.park",
    id: "33333333-0000",
  }))
    assert(!logs.includes(value), "found in the logs: " + what);
  console.log(
    "PASS: first and linked sign-in, refusals with reasons, extended without losing text, other person refused, sign-out, block, local accounts, nothing contacted but the test server, no secrets or names in logs",
  );
} catch (e) {
  if (process.env.SMOKE_VERBOSE)
    console.error(compose("logs", "--no-color", "--tail", "40"));
  throw e;
} finally {
  await browser?.close();
  try {
    compose("down", "--volumes");
  } finally {
    rmSync(lab, { recursive: true, force: true });
  }
}
