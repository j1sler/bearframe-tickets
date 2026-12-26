// backend/restore.ps1 against its own throwaway installation: good, missing, cut-off and wrong backups. After each failure
// the present tickets have to be there and the server has to answer. Also two restores at once, restores that are killed,
// and interrupted setups in the real container.
// Needs Docker and Windows PowerShell. Your own lab (port 7463) is not touched.
import assert from "node:assert/strict";
import { execFileSync, spawn, spawnSync } from "node:child_process";
import {
  copyFileSync,
  mkdirSync,
  mkdtempSync,
  readFileSync,
  readdirSync,
  rmSync,
  writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

const work = mkdtempSync(join(tmpdir(), "ticketweave restore ")), // With a space, on purpose.
  port = process.env.RESTORE_PORT ?? "7503",
  url = `http://127.0.0.1:${port}`;
const env = {
  ...process.env,
  COMPOSE_PROJECT_NAME: "ticketweave-restore",
  TW_LAB_DIR: join(work, "lab"),
  TW_PORT: port,
};
const options = { cwd: "backend", encoding: "utf8", env, maxBuffer: 1 << 26 };
const compose = (...args) =>
  execFileSync("docker", ["compose", ...args], {
    ...options,
    stdio: ["ignore", "pipe", process.env.SMOKE_VERBOSE ? "inherit" : "pipe"],
  }).trim();
const run = (...args) => {
  const r = spawnSync("docker", ["compose", ...args], options);
  return { code: r.status, text: r.stdout + r.stderr };
};
const sql = (query, database = "ticketweave") =>
  compose(
    ...["exec", "-T", "db", "psql", "-U", "tw_owner", "-d", database],
    ...["-Atc", query],
  );
const script = (backup) => [
  ...["-NoProfile", "-ExecutionPolicy", "Bypass"],
  ...["-File", "restore.ps1", "-Backup", backup],
];
function restore(backup, cwd = options.cwd) {
  const r = spawnSync("powershell", script(backup), { ...options, cwd });
  return { code: r.status, text: (r.stdout + r.stderr).replace(/\s+/g, " ") };
}
/** One that this test does not wait for. "until" kills it, and only it, as soon as it has said that. */
function begin(backup, until) {
  const child = spawn("powershell", script(backup), { cwd: options.cwd, env });
  const run = { from: Date.now(), text: "" };
  for (const stream of [child.stdout, child.stderr])
    stream.setEncoding("utf8").on("data", (part) => {
      run.text += part;
      if (until && run.text.includes(until)) child.kill();
    });
  // Not "close": what a killed run had started can go on and keep the output open.
  run.end = new Promise((done) =>
    child.on("exit", (code) => {
      run.to = Date.now();
      setTimeout(() => done({ ...run, code }), 200);
    }),
  );
  return run;
}
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const subjects = () =>
  sql("SELECT string_agg(subject, '|' ORDER BY number) FROM tickets");
/** Without the times in the names. */
const databases = () =>
  sql(
    "SELECT string_agg(regexp_replace(datname, '_[0-9]+_[0-9]+$', ''), ' ' ORDER BY datname) FROM pg_database WHERE datname LIKE 'ticketweave%'",
    "postgres",
  );
const replaced = () =>
  sql(
    "SELECT datname FROM pg_database WHERE datname LIKE 'ticketweave_before%' ORDER BY datname",
    "postgres",
  )
    .split(/\s+/)
    .filter(Boolean);
const drop = (names) => {
  for (const name of names)
    sql(`DROP DATABASE ${name} WITH (FORCE)`, "postgres");
};
/** Node keeps connections, and does not notice that the server closed one while this test waited for a command. */
const get = (path, more) =>
  fetch(url + path, more).catch(() => fetch(url + path, more));
const answers = () =>
  get("/health/ready").then(
    (r) => r.ok,
    () => false,
  );

try {
  compose("build", "server");

  // Setup, stopped at different points. Docker puts folders in the place of files that are missing.
  mkdirSync(env.TW_LAB_DIR);
  const file = (name) => join(env.TW_LAB_DIR, name);
  const kept = "A".repeat(43);
  writeFileSync(file("db-owner.pass"), kept);
  writeFileSync(file("db-app.pass.new"), "half");
  mkdirSync(file("admin.hash"));
  compose("up", "-d", "--wait", "db"); // The database now has the first password.
  const resumed = run("run", "--rm", "setup");
  assert.equal(resumed.code, 0, resumed.text);
  assert.match(
    resumed.text,
    /did not come to its end, or admin.hash was lost. These files stay as they are: db-owner.pass. New: db-app.pass.[\s\S]*Password.*: \S+/,
  );
  assert.equal(readFileSync(file("db-owner.pass"), "utf8"), kept);
  assert.deepEqual(readdirSync(env.TW_LAB_DIR).sort(), [
    "admin.hash",
    "db-app.pass",
    "db-owner.pass",
  ]);
  const password = resumed.text.match(/Password.*: (\S+)/)[1];
  compose("up", "-d", "--wait");
  const before = readFileSync(file("admin.hash"), "utf8");
  const again = run("run", "--rm", "setup");
  assert.equal(again.code, 1);
  assert.match(again.text, /already holds lab files. Setup is complete/);
  assert.equal(readFileSync(file("admin.hash"), "utf8"), before);

  // The password of the second setup opens the installation.
  const start = await fetch(url + "/api/v1/session");
  const cookie = start.headers.getSetCookie().map((c) => c.split(";")[0]);
  const signIn = await fetch(url + "/api/v1/session", {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      "X-CSRF-Token": (await start.json()).csrfToken,
      cookie: cookie.join("; "),
    },
    body: JSON.stringify({ username: "admin", password }),
  });
  assert.equal(signIn.status, 200, await signIn.text());
  const session = signIn.headers
    .getSetCookie()
    .map((c) => c.split(";")[0])
    .join("; ");
  const signedIn = async () =>
    (await get("/api/v1/tickets", { headers: { cookie: session } })).status;
  assert.equal(await signedIn(), 200);

  // The backup, as in backend/README.md, and one change after it.
  compose("run", "--rm", "migrate", "seed");
  const dump = join(work, "good.dump");
  const backUp = (path, database = "ticketweave") => {
    compose(
      ...["exec", "-T", "db", "pg_dump", "-U", "tw_owner", "-Fc"],
      ...["-f", "/tmp/tw.dump", database],
    );
    compose("cp", "db:/tmp/tw.dump", path);
    compose("exec", "-T", "db", "rm", "/tmp/tw.dump");
  };
  backUp(dump);
  const old = subjects();
  sql(
    "UPDATE tickets SET subject = 'Written after the backup' WHERE number = (SELECT min(number) FROM tickets)",
  );
  const present = subjects();
  assert.notEqual(old, present);

  // What must not replace anything.
  const bytes = readFileSync(dump);
  const bad = { missing: join(work, "missing.dump") };
  const make = (name, content) =>
    writeFileSync((bad[name] = join(work, name + ".dump")), content);
  make("empty", "");
  make("text", "This is not a backup.");
  make("cut in the middle", bytes.subarray(0, bytes.length >> 1));
  make("cut near the end", bytes.subarray(0, bytes.length - 40));
  make("cut in the list of contents", bytes.subarray(0, 2000));
  sql("CREATE DATABASE other", "postgres");
  backUp((bad["empty database"] = join(work, "other.dump")), "other");
  sql("CREATE TABLE users (id int)", "other");
  backUp((bad["another database"] = join(work, "another.dump")), "other");
  sql("DROP DATABASE other", "postgres");
  // A backup from a newer version.
  sql(
    `INSERT INTO "__EFMigrationsHistory" VALUES ('29990101000000_Later', '10')`,
  );
  backUp((bad["newer version"] = join(work, "newer.dump")));
  sql(`DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '2999%'`);
  for (const [name, path] of Object.entries(bad)) {
    const r = restore(path);
    assert.equal(r.code, 1, name + ": " + r.text);
    assert.match(r.text, /Nothing was replaced/, name);
    assert.equal(subjects(), present, name);
    assert.equal(databases(), "ticketweave", name);
    assert(await answers(), name + ": the server does not answer");
    assert.equal(await signedIn(), 200, name);
    assert.equal(
      compose("exec", "-T", "db", "sh", "-c", "ls /tmp"),
      "",
      name + ": a copy stayed in the container",
    );
  }

  /** The script had stopped the server by then, and starts it again itself. */
  async function goesOn(what) {
    assert.match(what.text.replace(/\s+/g, " "), /Nothing was replaced/);
    assert.equal(what.code, 1, what.text);
    assert.equal(subjects(), present);
    for (let i = 0; i < 60 && !(await answers()); i++) await sleep(500);
    assert.equal(await signedIn(), 200);
  }
  // The last step fails: the new name for the present database is taken, so neither of the two may be renamed. The name has
  // the time of the start in it, so the names of the next 30 seconds are all taken.
  const two = (n) => String(n).padStart(2, "0"),
    taken = Array.from({ length: 30 }, (_, i) => {
      const t = new Date(Date.now() + 5000 + i * 1000);
      return `ticketweave_before_${t.getFullYear()}${two(t.getMonth() + 1)}${two(t.getDate())}_${two(t.getHours())}${two(t.getMinutes())}${two(t.getSeconds())}`;
    });
  const free = Date.now() + 6000;
  compose(
    ...["exec", "-T", "db", "psql", "-U", "tw_owner", "-d", "postgres", "-q"],
    ...taken.flatMap((name) => ["-c", `CREATE DATABASE ${name}`]),
  );
  await sleep(Math.max(0, free - Date.now()));
  const late = restore(dump);
  assert.match(late.text, /already exists/);
  await goesOn(late);
  assert.equal(replaced().length, taken.length);
  drop(taken);

  // Somebody changes the second database after it was looked at. It is not the one that was checked any more.
  const disturbed = begin(dump);
  while (!disturbed.text.includes("It works, with 24 tickets")) await sleep(50);
  const trial = sql(
    "SELECT datname FROM pg_database WHERE datname LIKE 'ticketweave_trial%'",
    "postgres",
  );
  assert.match(trial, /^ticketweave_trial_\d{8}_\d{6}$/); // Not the one of another run.
  sql("TRUNCATE tickets CASCADE", trial);
  const noticed = await disturbed.end;
  assert.match(noticed.text.replace(/\s+/g, " "), /has changed since/);
  await goesOn(noticed);
  assert.equal(databases(), "ticketweave");

  // The good one, three times. Nothing that was in use is deleted, also not after the wrong backup.
  const newest = "Written after the backup";
  const first = (database) =>
    sql("SELECT subject FROM tickets ORDER BY number LIMIT 1", database);
  for (const round of [1, 2, 3]) {
    const r = restore(dump);
    assert.equal(r.code, 0, r.text);
    assert.equal(subjects(), old);
    assert.equal(
      databases(),
      "ticketweave" + " ticketweave_before".repeat(round),
    );
    for (const name of replaced())
      assert(r.text.includes(`dropdb -U tw_owner ${name}`), r.text);
    assert.equal(first(replaced()[0]), newest);
    if (round < 3) {
      compose("up", "-d", "--wait");
      assert.equal(await signedIn(), 401); // The session is in the backup, and must not count again.
    }
  }
  drop(replaced());

  /** Every ticket is there, and what was newer than the backup is in a database from before. */
  const nothingLost = (mark, at) => {
    assert.equal(subjects(), old, at);
    const all = replaced();
    for (const name of all)
      assert.equal(sql("SELECT count(*) FROM tickets", name), "24", at);
    assert.equal(all.filter((name) => first(name) === mark).length, 1, at);
    assert.doesNotMatch(databases(), /trial/, at);
    drop(all);
  };
  const write = (mark) =>
    sql(
      `UPDATE tickets SET subject = '${mark}' WHERE number = (SELECT min(number) FROM tickets)`,
    );

  // Two at once, in all parts of the first one.
  let refused = 0;
  for (const pause of [0, 1, 2, 3.5, 5, 5.5, 7]) {
    const at = `${pause} seconds apart`;
    write(at);
    const one = begin(dump);
    await sleep(pause * 1000);
    const other = begin(dump);
    const pair = await Promise.all([one.end, other.end]);
    const good = pair.filter((r) => r.code === 0),
      said = pair.map((r) => r.text).join("\n");
    for (const r of pair)
      if (r.code !== 0) {
        assert.match(r.text, /A restore is running already/, at + said);
        refused++;
      }
    // Both can only be right one after the other.
    assert(
      good.length === 1 || (good.length === 2 && one.to < other.from + 2000),
      at + said,
    );
    nothingLost(at, at + said);
  }
  assert(refused >= 4, `Only ${refused} pairs were at the same time.`);

  // Killed in the middle, at different points. The next one works.
  for (const until of [
    "1. Trying",
    "It works, with",
    "2. Stopping",
    "Done, with",
  ]) {
    write(until);
    compose("up", "-d", "--wait");
    const killed = await begin(dump, until).end;
    assert.notEqual(killed.code, 0, killed.text);
    const next = restore(dump);
    assert.equal(next.code, 0, until + next.text);
    nothingLost(until, until + next.text);
  }

  // From a folder with signs that PowerShell reads as a pattern, and with a path that starts there.
  const odd = join(work, "Tickets [2]");
  mkdirSync(odd);
  for (const name of ["compose.yaml", "compose.override.yaml", "restore.ps1"])
    copyFileSync(join("backend", name), join(odd, name));
  copyFileSync(dump, join(odd, "good [1].dump"));
  const strange = restore(".\\good [1].dump", odd);
  assert.equal(strange.code, 0, strange.text);
  assert.equal(subjects(), old);

  // Into a new installation with other passwords, as after a reset.
  compose("down", "--volumes");
  rmSync(env.TW_LAB_DIR, { recursive: true });
  mkdirSync(env.TW_LAB_DIR);
  compose("run", "--rm", "setup");
  const fresh = restore(dump);
  assert.equal(fresh.code, 0, fresh.text);
  assert.equal(databases(), "ticketweave");
  compose("up", "-d", "--wait");
  assert.equal(subjects(), old);
  assert(await answers());
  console.log(
    `PASS: setup after an interruption, ${Object.keys(bad).length} bad backups, a failure in the last step and a second database that changed, all without a loss, restore three times, ${refused} of 7 second restores refused while one was running, killed at 4 points, a folder with brackets, and into a new installation`,
  );
} finally {
  try {
    compose("down", "--volumes");
  } finally {
    rmSync(work, { recursive: true, force: true });
  }
}
