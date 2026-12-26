// The directory connector in its real container against a throwaway Active Directory with made-up people.
// Needs Docker and Microsoft Edge. Your own lab (port 7463) is not touched, and nothing here reaches the internet
// after the images are built.
import { chromium } from "playwright";
import assert from "node:assert/strict";
import { execFileSync, spawnSync } from "node:child_process";
import {
  copyFileSync,
  mkdirSync,
  mkdtempSync,
  rmSync,
  writeFileSync,
} from "node:fs";
import { randomBytes } from "node:crypto";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { serverImage } from "./smoke-tls.mjs";

const lab = mkdtempSync(join(tmpdir(), "ticketweave-directory-")),
  port = 7474,
  url = `http://127.0.0.1:${port}`,
  crowd = 1100;
const secret = () => "Aa1-" + randomBytes(18).toString("hex");
const env = {
  ...process.env,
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
const files = [
  "compose",
  "-p",
  "ticketweave-directory",
  "-f",
  "backend/compose.yaml",
  "-f",
  "backend/compose.directory-test.yaml",
];
const compose = (...args) => docker(...files, ...args);
const pause = (ms) => new Promise((r) => setTimeout(r, ms));
async function until(what, check, seconds = 90) {
  for (const end = Date.now() + seconds * 1000; Date.now() < end;) {
    // The pause also keeps Node alive while a connection hangs during a start.
    if (await Promise.race([check(), pause(4000)])) return;
    await pause(500);
  }
  throw new Error("Timed out: " + what);
}

/** One run of the connector in a fresh container. Returns its exit code and output. */
function connect(mode = "once", extra = {}) {
  const run = spawnSync(
    "docker",
    [...files, "run", "--rm", "--no-deps", "connector", "directory-sync", mode],
    { encoding: "utf8", env: { ...env, ...extra } },
  );
  return { code: run.status, text: run.stdout + run.stderr };
}
/** Runs a script inside the test directory. */
const inside = (script) =>
  execFileSync("docker", [...files, "exec", "-T", "dc1", "bash", "-se"], {
    encoding: "utf8",
    env,
    input: script,
    maxBuffer: 1 << 26,
  });
const sql = (query) =>
  compose(
    ...["exec", "-T", "db", "psql", "-U", "tw_owner", "-d", "ticketweave"],
    ...["-Atc", query],
  ).trim();
const person = (username) =>
  sql(
    `SELECT display_name || '|' || role || '|' || blocked FROM users WHERE source = 'Directory' AND user_name = '${username}'`,
  );

let browser;
try {
  // Secrets and certificates, all made here and thrown away at the end.
  compose("build");
  const setup = (command) =>
    docker(
      ...["run", "--rm", "-v", `${lab}:/lab`],
      ...["-e", "TicketWeave__LabDirectory=/lab"],
      ...[serverImage, command],
    );
  const adminPassword = setup("bootstrap").match(/Password.*: (\S+)/)[1];
  setup("directory-setup");
  mkdirSync(join(lab, "certificates"));
  docker(
    ...["run", "--rm", "-v", `${join(lab, "certificates")}:/certificates`],
    ...["ticketweave-test-directory", "bash", "/certificates.sh"],
  );
  const trust = (ca) =>
    copyFileSync(
      join(lab, "certificates", ca + ".crt"),
      join(lab, "directory-ca.pem"),
    );
  trust("ca");
  const readerPassword = secret();
  const connectAs = (password) =>
    writeFileSync(join(lab, "directory.pass"), password);
  connectAs(readerPassword);
  writeFileSync(join(lab, "directory-admin.pass"), secret());
  compose("up", "-d", "db", "migrate", "server", "door", "dc1");

  const cookies = new Map();
  let token;
  async function api(method, path, body) {
    const r = await fetch(url + "/api/v1" + path, {
      method,
      headers: {
        cookie: [...cookies].map(([k, v]) => `${k}=${v}`).join("; "),
        ...(token && { "X-CSRF-Token": token }),
        ...(body && { "Content-Type": "application/json" }),
      },
      body: body && JSON.stringify(body),
    });
    for (const c of r.headers.getSetCookie()) {
      const [k, v] = c.split(";")[0].split(/=(.*)/);
      cookies.set(k, v);
    }
    const text = await r.text();
    return { status: r.status, body: text ? JSON.parse(text) : undefined };
  }
  await until("server", () =>
    fetch(url + "/health/ready").then(
      (r) => r.ok,
      () => false,
    ),
  );
  token = (await api("GET", "/session")).body.csrfToken;
  const session = await api("POST", "/session", {
    username: "admin",
    password: adminPassword,
  });
  token = session.body.csrfToken;
  const status = async () => (await api("GET", "/directory")).body;
  assert.equal((await status()).runs.length, 0);

  // People, groups inside groups, special characters, and enough people for several pages.
  await until("directory", () => {
    try {
      return inside("samba-tool user list").includes("Administrator");
    } catch {
      return false;
    }
  });
  inside(`
    add() { samba-tool user create "$1" --random-password --given-name="$2" --surname="$3" > /dev/null; }
    samba-tool user create reader '${readerPassword}' > /dev/null
    for g in 'TicketWeave Users' 'TicketWeave Agents (IT)' 'Helpdesk' 'Night shift' 'Reception'; do samba-tool group add "$g" > /dev/null; done
    add lena.park Lena Park; add owen.reed Owen Reed; add alex.morgan Alex Morgan; add mira.chen Mira Chen
    add zoe.mueller 'Zoë' 'Müller-Özil'; add gone.already Gone Already; add outsider Out Sider; add expired.one Expired One; add front.desk Front Desk
    add admin Not TheAdmin
    samba-tool user disable gone.already
    samba-tool user setexpiry expired.one --days=-2 > /dev/null 2>&1 || true
    samba-tool group addmembers 'TicketWeave Users' lena.park,owen.reed,mira.chen,zoe.mueller,gone.already,expired.one,admin > /dev/null
    samba-tool group addmembers 'Night shift' mira.chen > /dev/null
    samba-tool group addmembers 'Helpdesk' 'alex.morgan,Night shift' > /dev/null
    samba-tool group addmembers 'TicketWeave Agents (IT)' Helpdesk > /dev/null
    samba-tool group addmembers 'TicketWeave Users' Reception > /dev/null
    samba-tool group addmembers Reception front.desk > /dev/null
  `);
  const expires = inside(
    `ldbsearch -H /var/lib/samba/private/sam.ldb '(sAMAccountName=expired.one)' accountExpires`,
  ).match(/accountExpires: (\d+)/)[1];
  if (expires === "0" || BigInt(expires) > 9000000000000000000n)
    inside(
      `printf 'dn: CN=Expired One,CN=Users,DC=lab,DC=example\\nchangetype: modify\\nreplace: accountExpires\\naccountExpires: 133000000000000000\\n' | ldbmodify -H /var/lib/samba/private/sam.ldb > /dev/null`,
    );
  const crowdLdif = Array.from({ length: crowd }, (_, i) =>
    [
      `dn: CN=Crowd ${i},CN=Users,DC=lab,DC=example`,
      "objectClass: user",
      `sAMAccountName: crowd${i}`,
      "userAccountControl: 544",
    ].join("\n"),
  ).join("\n\n");
  const join1100 =
    "dn: CN=Reception,CN=Users,DC=lab,DC=example\nchangetype: modify\nadd: member\n" +
    Array.from(
      { length: crowd },
      (_, i) => `member: CN=Crowd ${i},CN=Users,DC=lab,DC=example`,
    ).join("\n");
  inside(
    `cat > /tmp/crowd.ldif <<'END'\n${crowdLdif}\nEND\ncat > /tmp/join.ldif <<'END'\n${join1100}\nEND\nldbadd -H /var/lib/samba/private/sam.ldb /tmp/crowd.ldif > /dev/null\nldbmodify -H /var/lib/samba/private/sam.ldb /tmp/join.ldif > /dev/null\n`,
  );

  // Everything that must be refused, before there is anything to lose.
  const refused = async (code, run) => {
    assert.equal(run.code, 3, run.text);
    assert.equal((await status()).runs[0].errorCode, code, run.text);
  };
  trust("other");
  await refused("unreachable_or_untrusted", connect());
  trust("ca");
  await refused(
    "unreachable_or_untrusted",
    connect("once", { TW_TEST_HOST: "wrong.lab.example" }),
  );
  connectAs("not-the-password");
  await refused("sign_in_refused", connect());
  connectAs("");
  await refused("password_missing", connect());
  connectAs(readerPassword);
  await refused(
    "group_missing",
    connect("once", { TW_TEST_AGENTS: "CN=No Such Group,DC=lab,DC=example" }),
  );
  assert.equal((await status()).lastGoodRunAt, null);
  assert.equal(
    sql("SELECT count(*) FROM users WHERE source = 'Directory'"),
    "0",
  );

  // A trial changes nothing, the first run creates everyone.
  const trial = connect("try");
  assert.equal(trial.code, 0, trial.text);
  assert.equal(
    sql("SELECT count(*) FROM users WHERE source = 'Directory'"),
    "0",
  );
  const began = Date.now();
  const first = connect();
  const took = Date.now() - began;
  assert.equal(first.code, 0, first.text);
  assert.equal(
    sql("SELECT count(*) FROM users WHERE source = 'Directory'"),
    String(crowd + 6),
  );
  assert.equal(person("lena.park"), "Lena Park|Requester|false");
  assert.equal(person("alex.morgan"), "Alex Morgan|Agent|false"); // One group deeper.
  assert.equal(person("mira.chen"), "Mira Chen|Agent|false"); // Two deeper, and also a requester.
  assert.equal(person("zoe.mueller"), "Zoë Müller-Özil|Requester|false");
  for (const nobody of ["gone.already", "expired.one", "outsider", "admin"])
    assert.equal(person(nobody), "", nobody);
  const report = await status();
  const changes = await api(
    "GET",
    `/directory/runs/${report.runs[0].id}/changes?pageSize=1`,
  );
  assert.deepEqual(
    [report.runs[0].conflicts, changes.body.total, changes.body.items[0]],
    [
      1,
      crowd + 7,
      {
        kind: "conflict",
        username: "admin",
        name: "Not TheAdmin",
        detail: "username_taken",
      },
    ],
  );
  // The same IDs as Windows tools show.
  const sid = inside(
    `ldbsearch -H /var/lib/samba/private/sam.ldb '(sAMAccountName=lena.park)' objectSid objectGUID`,
  );
  assert.equal(
    sql(
      "SELECT subject || ' ' || security_id FROM external_identities i JOIN users u ON u.id = i.user_id WHERE user_name = 'lena.park'",
    ),
    sid.match(/objectGUID: (\S+)/)[1] + " " + sid.match(/objectSid: (\S+)/)[1],
  );
  assert.equal(connect().code, 0);
  assert.equal((await status()).runs[0].changes, 0);

  // Everyday changes.
  inside(`
    samba-tool user rename lena.park --samaccountname=lena.reed --display-name='Lena Reed' > /dev/null
    samba-tool user disable owen.reed
    samba-tool user delete zoe.mueller > /dev/null
    samba-tool group removemembers 'Night shift' mira.chen > /dev/null
    samba-tool group addmembers 'TicketWeave Users' outsider > /dev/null
  `);
  assert.equal(connect().code, 0);
  assert.equal(person("lena.park"), "");
  assert.equal(person("lena.reed"), "Lena Reed|Requester|false");
  assert.equal(person("owen.reed"), "Owen Reed|Requester|true");
  assert.equal(person("zoe.mueller"), "Zoë Müller-Özil|Requester|true");
  assert.equal(person("mira.chen"), "Mira Chen|Requester|false");
  assert.equal(person("outsider"), "Out Sider|Requester|false");
  // Someone new with the name of someone deleted is someone new.
  inside(`samba-tool user create zoe.mueller --random-password --given-name=Another --surname=Zoe > /dev/null
    samba-tool group addmembers 'TicketWeave Users' zoe.mueller > /dev/null
    samba-tool user enable owen.reed`);
  assert.equal(connect().code, 0);
  assert.equal(person("zoe.mueller"), "Zoë Müller-Özil|Requester|true");
  assert.equal(person("owen.reed"), "Owen Reed|Requester|false");
  assert.equal((await status()).runs[0].conflicts, 2);

  // An administrator's mistake: the big group falls out. Nothing happens until someone approves it in the page.
  inside(
    `samba-tool group removemembers 'TicketWeave Users' Reception > /dev/null`,
  );
  await refused("too_many_losses", connect());
  assert.equal(
    sql("SELECT count(*) FROM users WHERE source = 'Directory' AND blocked"),
    "1",
  );
  browser = await chromium.launch({ channel: "msedge" });
  const context = await browser.newContext({
    reducedMotion: "reduce",
    viewport: { width: 1440, height: 920 },
  });
  const p = await context.newPage(),
    errors = [];
  p.setDefaultTimeout(8000);
  p.on("pageerror", (e) => errors.push(e.message));
  p.on(
    "console",
    (m) =>
      m.type() === "error" &&
      !/net::ERR_FAILED/.test(m.text()) &&
      errors.push(m.text()),
  );
  const button = (s) => p.getByRole("button", { name: s, exact: true });
  const shot = (n) => p.screenshot({ path: `artifacts/${n}.png` });
  const fit = async () =>
    assert(
      await p.evaluate(
        () => document.documentElement.scrollWidth <= innerWidth,
      ),
      "overflow " + p.viewportSize().width,
    );
  await p.goto(url);
  await p.getByLabel("Username").fill("admin");
  await p.getByLabel("Password").fill(adminPassword);
  await button("Sign in").click();
  await button("Accounts").click();
  await p.getByLabel("Search accounts").fill("alex");
  await p.getByText("No sign-in yet").first().waitFor();
  await p.locator("tbody tr button").first().click();
  assert(await p.getByLabel("Name", { exact: true }).isDisabled());
  assert(await p.getByLabel("Role", { exact: true }).isDisabled());
  assert.equal(await button("Set a new password…").count(), 0);
  await p.keyboard.press("Escape");
  await button("Directory").click();
  await p.getByText("Waiting for approval").first().waitFor();
  // The second part gets lost once.
  await p.route("**/changes?page=2*", (r) => r.abort(), { times: 1 });
  await p.getByRole("button", { name: /Show more · 50 of/ }).click();
  await p.getByRole("alert").getByText("cannot be reached").waitFor();
  await button("Try again").click();
  await p.getByRole("button", { name: /Show more · 100 of/ }).waitFor();
  await p.evaluate(() => scrollTo(0, 0));
  await shot("api-directory");
  for (const width of [1024, 390, 320]) {
    await p.setViewportSize({ width, height: 920 });
    await fit();
    if (width === 390) await shot("api-directory-mobile");
  }
  await p.setViewportSize({ width: 1440, height: 920 });
  await button("Review and approve…").click();
  await p
    .getByRole("dialog")
    .getByText(`${crowd + 1} of ${crowd + 6} people`)
    .waitFor();
  await shot("api-directory-approve");
  await button("Approve and apply").click();
  await p.getByRole("status").filter({ hasText: "are applied" }).waitFor();
  await p.getByText("Approved by Administrator").waitFor();
  // Someone has to look at the conflicts, so there is no green circle.
  await p.getByText(/^Up to date, \d+ conflicts?$/).waitFor();
  assert.equal(await p.locator('.mark [fill="var(--healthy)"]').count(), 0);
  assert.equal(
    sql("SELECT count(*) FROM users WHERE source = 'Directory' AND blocked"),
    String(crowd + 2),
  );

  assert.deepEqual(errors, []);
  await browser.close();

  // The connector is removed while a list that makes somebody an agent lies ready. The server starts without the overlay.
  const member = (what) =>
    inside(
      `samba-tool group ${what}members 'TicketWeave Agents (IT)' lena.reed > /dev/null`,
    );
  /** The server is started anew here, so an answer can fail. */
  const settled = (check) => status().then(check).catch(() => false);
  member("add");
  compose("stop", "server");
  connect();
  assert.equal(
    sql("SELECT count(*) FROM directory_snapshots WHERE run_id IS NULL"),
    "1",
  );
  docker(
    ...["compose", "-p", "ticketweave-directory", "-f", "backend/compose.yaml"],
    ...["up", "-d", "--no-deps", "server"],
  );
  await until(
    "list closed",
    () => settled((x) => x.runs[0].errorCode === "directory_off"),
  );
  assert.equal(person("lena.reed"), "Lena Reed|Requester|false");
  member("remove");
  compose("up", "-d", "--no-deps", "server");
  await until("server again", () => settled((x) => x.runs));

  // As a service: runs by itself, survives an outage of the directory and of the database, and stops quickly.
  compose("up", "-d", "--no-deps", "connector");
  const runs = async () => (await status()).runs[0];
  const newest = (await runs()).id;
  await until("own run", async () => (await runs()).id !== newest);
  compose("stop", "dc1");
  await until(
    "outage noticed",
    async () => (await runs()).errorCode === "unreachable_or_untrusted",
    100,
  );
  assert.equal(person("lena.reed"), "Lena Reed|Requester|false");
  compose("stop", "db");
  await pause(65000);
  compose("start", "db");
  const outage =
    (await until(
      "database",
      async () => (await api("GET", "/directory")).status === 200,
    ),
    (await runs()).id);
  await until("runs again", async () => (await runs()).id !== outage, 100);
  const stopping = Date.now();
  compose("stop", "connector");
  assert(Date.now() - stopping < 8000, "The connector did not stop by itself.");

  // It can reach neither the internet nor the other way round, and has no more rights than it needs.
  const container = compose("ps", "-aq", "connector").trim();
  const facts = JSON.parse(docker("inspect", container))[0];
  assert.deepEqual(facts.HostConfig.PortBindings ?? {}, {});
  assert(facts.HostConfig.ReadonlyRootfs);
  for (const network of Object.keys(facts.NetworkSettings.Networks))
    assert.equal(
      JSON.parse(docker("network", "inspect", network))[0].Internal,
      true,
      network,
    );

  const logs = compose("logs", "--no-color", "connector", "server");
  for (const [name, value] of Object.entries({
    adminPassword,
    readerPassword,
    person: "Lena",
    username: "lena.reed",
  }))
    assert(!logs.includes(value), "found in the logs: " + name);
  console.log(
    `PASS: ${crowd + 6} people in ${(took / 1000).toFixed(1)} s, wrong CA, name, password and group refused, nested groups, rename, block, reused name, safety stop, approval, outages, a list left over when the connector was removed, no secrets or names in logs`,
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
