// The encryption itself, the renewal of the certificate, and what the containers can reach. With the real containers, for
// this PC only. Needs Docker and Microsoft Edge. Run with --https.
import { chromium } from "playwright";
import assert from "node:assert/strict";
import tls from "node:tls";
import http from "node:http";
import net from "node:net";
import { once } from "node:events";
import { execFileSync } from "node:child_process";
import {
  existsSync,
  mkdtempSync,
  readFileSync,
  rmSync,
  writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { host, secure, serverImage, site } from "./smoke-tls.mjs";

assert(secure, "Run this with --https.");
const lab = mkdtempSync(join(tmpdir(), "ticketweave-https-")),
  port = 7477,
  here = site(port, lab);
const env = {
  ...process.env,
  ...here.env,
  TW_LAB_DIR: lab,
  TW_PORT: String(port),
  MSYS_NO_PATHCONV: "1",
};
const docker = (...args) =>
  execFileSync("docker", args, {
    encoding: "utf8",
    env,
    stdio: ["ignore", "pipe", process.env.SMOKE_VERBOSE ? "inherit" : "pipe"],
  });
const composeWith = (more, ...args) =>
  docker(
    ...["compose", "-p", "ticketweave-https", "-f", "backend/compose.yaml"],
    ...here.files,
    ...more,
    ...args,
  );
const compose = (...args) => composeWith([], ...args);
/** For BearFrame Monitor on this PC. */
const forEvents = ["-f", "backend/compose.override.yaml"];
/** The maintainer's network of virtual machines. Not part of the public files. */
const network = "backend/compose.network.yaml";
const pause = (ms) => new Promise((r) => setTimeout(r, ms));
async function until(what, check, seconds = 30) {
  for (const end = Date.now() + seconds * 1000; Date.now() < end;) {
    if (await check()) return;
    await pause(300);
  }
  throw new Error("Timed out: " + what);
}
const file = (...path) => join(lab, ...path);

/** One handshake. Says "ok" or why not, and which certificate was shown. */
const shake = (options = {}) =>
  new Promise((done) => {
    const socket = tls.connect(
      {
        host: "127.0.0.1",
        port,
        servername: host,
        ca: readFileSync(file("ca", "ca.crt")),
        ALPNProtocols: ["h2", "http/1.1"],
        timeout: 4000,
        ...options,
      },
      () => {
        const c = socket.getPeerCertificate();
        done({
          result: "ok",
          serial: c.serialNumber,
          protocol: socket.getProtocol(),
          alpn: socket.alpnProtocol,
        });
        socket.destroy();
      },
    );
    socket.on("timeout", () => socket.destroy(new Error("timeout")));
    socket.on("error", (e) => done({ result: e.code + " " + e.message }));
  });

/** Looks at the network with the eyes of a container, from a helper that shares its network. */
function reach(service) {
  const id = compose("ps", "-q", service).trim();
  const facts = JSON.parse(docker("inspect", id))[0].NetworkSettings.Networks;
  // Every way that could lead to this PC: its names, its address in Docker Desktop, and the near end of each network.
  const ways = [
    "host.docker.internal",
    "gateway.docker.internal",
    "192.168.65.254",
    ...Object.values(facts)
      .map((x) => x.Gateway)
      .filter(Boolean),
  ];
  const script = `
    const n = require("net");
    const t = (h, p) => new Promise((r) => {
      const s = n.connect({ host: h, port: p, timeout: 2500 }, () => (r(true), s.destroy()));
      s.on("error", () => r(false)); s.on("timeout", () => (r(false), s.destroy()));
    });
    // The near ones first: names that nobody answers keep the later questions waiting.
    (async () => console.log(JSON.stringify({
      database: await t("db", 5432), server: await t("server", 7463),
      internet: await t("1.1.1.1", 443), names: await new Promise((r) => require("dns").lookup("example.com", (e) => r(!e))),
      thisPc: (await Promise.all(${JSON.stringify(ways)}.map((w) => t(w, ${bait.address().port})))).some(Boolean),
    })))()`;
  const image = readFileSync("backend/Dockerfile", "utf8").match(
    /node:22-alpine@\S+/,
  )[0];
  return JSON.parse(
    docker(
      ...["run", "--rm", "--network", `container:${id}`, image],
      ...["node", "-e", script],
    ),
  );
}

// Something on this PC that a container could reach. Without it, "not reachable" would prove nothing.
const bait = net.createServer((s) => s.destroy()).listen(0, "127.0.0.1");
await once(bait, "listening");

let browser;
try {
  compose("build", "server");
  const adminPassword = docker(
    ...["run", "--rm", "-v", `${lab}:/lab`],
    ...["-e", "TicketWeave__LabDirectory=/lab"],
    ...[serverImage, "bootstrap"],
  ).match(/Password.*: (\S+)/)[1];
  here.certificate(docker);
  // Healthy with a certificate that is not for localhost.
  compose("up", "-d", "--wait", "door");
  assert(await here.ready());

  // Who trusts the lab CA gets in, under the right name, with a current protocol.
  const first = await shake();
  assert.deepEqual(
    [first.result, first.protocol, first.alpn],
    ["ok", "TLSv1.3", "h2"],
  );
  assert.equal((await shake({ maxVersion: "TLSv1.2" })).protocol, "TLSv1.2");
  assert.match((await shake({ ca: [] })).result, /UNABLE_TO_|SELF_SIGNED/);
  assert.match(
    (await shake({ servername: "other.lab.test" })).result,
    /ALTNAME/,
  );
  for (const old of ["TLSv1", "TLSv1.1"])
    assert.match(
      (
        await shake({
          minVersion: old,
          maxVersion: old,
          ciphers: "DEFAULT@SECLEVEL=0",
        })
      ).result,
      /alert protocol version|ECONNRESET/i,
    );
  const plain = await new Promise((done) =>
    http
      .get({ host: "127.0.0.1", port, headers: { Host: host } }, (r) =>
        done(r.statusCode),
      )
      .on("error", (e) => done(e.code)),
  );
  assert.equal(typeof plain, "string", "Plain HTTP was answered: " + plain);

  // A certificate from a CA with one more step in between, put in place while the server runs.
  const openssl = (script) =>
    docker(
      ...["run", "--rm", "--network", "none", "-v", `${lab}:/w`, "-w", "/w"],
      ...["--entrypoint", "sh", serverImage, "-ec", script],
    );
  const leaf = (days) => `
    openssl req -newkey rsa:2048 -nodes -keyout leaf.key -subj /CN=${host} -out leaf.csr
    printf 'subjectAltName=DNS:${host}\\nextendedKeyUsage=serverAuth\\n' > leaf.ext
    openssl x509 -req -in leaf.csr -CA mid.crt -CAkey mid.key -CAcreateserial -days ${days} -extfile leaf.ext -out leaf.crt`;
  openssl(`exec 2>/dev/null
    openssl req -x509 -newkey rsa:2048 -nodes -keyout root.key -subj '/CN=Test root' -days 30 -addext basicConstraints=critical,CA:TRUE -addext keyUsage=critical,keyCertSign -out root.crt
    openssl req -newkey rsa:2048 -nodes -keyout mid.key -subj '/CN=Test step' -out mid.csr
    printf 'basicConstraints=critical,CA:TRUE,pathlen:0\\nkeyUsage=critical,keyCertSign\\n' > mid.ext
    openssl x509 -req -in mid.csr -CA root.crt -CAkey root.key -CAcreateserial -days 30 -extfile mid.ext -out mid.crt
    ${leaf(29)}`);
  const text = (name) => readFileSync(file(name), "utf8");
  const root = text("root.crt");
  const put = (...crt) => {
    writeFileSync(file("tls", "ca.crt"), root);
    writeFileSync(file("tls", "server.key"), text("leaf.key"));
    writeFileSync(file("tls", "server.crt"), crt.join("\n"));
  };
  const refusals = () =>
    compose("logs", "--no-color", "server").split("is not used").length;
  const refused = async (what, ...crt) => {
    const before = refusals();
    put(...crt);
    await until(what, () => refusals() > before);
  };
  put(text("leaf.crt"), text("mid.crt"));
  await until(
    "certificate with a step in between",
    async () => (await shake({ ca: root })).result === "ok",
  );
  const second = await shake({ ca: root });
  assert.notEqual(second.serial, first.serial);

  // The administrator hears about the end, and about a file that cannot be used. Everyone else goes on working.
  browser = await chromium.launch(here.launch());
  const context = await browser.newContext({
    ...here.context,
    reducedMotion: "reduce",
    viewport: { width: 1440, height: 920 },
  });
  const p = await context.newPage(),
    errors = [];
  p.setDefaultTimeout(8000);
  p.on("pageerror", (e) => errors.push(e.message));
  p.on("console", (m) => m.type() === "error" && errors.push(m.text()));
  await p.goto(here.url);
  await p.getByLabel("Username").fill("admin");
  await p.getByLabel("Password").fill(adminPassword);
  await p.getByRole("button", { name: "Sign in" }).click();
  const banner = p.getByRole("status").filter({ hasText: "certificate" });
  await banner.getByText("Renew it before that").waitFor();
  for (const c of await context.cookies())
    assert(c.secure && c.name.startsWith("__Host-"), c.name);
  await refused("missing step noticed", text("leaf.crt"));
  assert.equal((await shake({ ca: root })).serial, second.serial);
  await refused("damaged file noticed", "damaged");
  await p.reload();
  await banner.getByText("cannot be used").waitFor();
  assert.equal((await shake({ ca: root })).serial, second.serial);
  await p.screenshot({ path: "artifacts/api-certificate.png" });
  for (const width of [1024, 390, 320]) {
    await p.setViewportSize({ width, height: 920 });
    assert(
      await p.evaluate(
        () => document.documentElement.scrollWidth <= innerWidth,
      ),
      "overflow " + width,
    );
    if (width === 390)
      await p.screenshot({ path: "artifacts/api-certificate-mobile.png" });
  }
  await p.setViewportSize({ width: 1440, height: 920 });
  // The usual way to renew, with the lab's own CA again. Nobody has to trust anything new.
  here.certificate(docker);
  await until(
    "renewed certificate",
    async () => (await shake()).result === "ok",
  );
  await p.reload();
  await p.getByRole("button", { name: "Sign out" }).waitFor();
  await p.waitForTimeout(500);
  assert.equal(await banner.count(), 0);

  // Events from Monitor need the file for this PC. This stack was started without it.
  const send = async (key) =>
    (
      await here.ask({
        method: "POST",
        path: "/api/v1/events",
        headers: {
          Authorization: "Bearer " + key,
          "Content-Type": "application/json",
        },
        body: JSON.stringify({
          contractVersion: 1,
          eventId: "incident:1:opened",
          externalReference: "incident:1",
          subject: "Made-up outage",
          description: "Nothing happened.",
          type: "incident",
          priority: "low",
          category: "network",
          observedAt: "2026-12-24T12:00:00Z",
        }),
      })
    ).status;
  const button = (name) => p.getByRole("button", { name, exact: true });
  const refusal = p.getByText("This server does not accept messages");
  const integrations = async () => {
    await p.goto(here.url);
    await button("Integrations").click();
    await p.getByRole("heading", { name: "Connections" }).waitFor();
  };
  await integrations();
  await refusal.waitFor();
  assert.equal(await button("New connection").count(), 0);
  composeWith(forEvents, "up", "-d", "--wait", "door");
  await integrations();
  await button("New connection").click();
  await button("Create connection").click();
  const key = await p.getByLabel("Key", { exact: true }).inputValue();
  await button("I have copied it").click();
  assert.equal(await refusal.count(), 0);
  assert.equal(await send(key), 200);
  // The same database without the file: the connection is still there, and its key does nothing.
  compose("up", "-d", "--wait", "door");
  assert.equal(await send(key), 404);
  await integrations();
  await refusal.waitFor();
  await p.getByText("see “HTTPS” in backend/README.md").waitFor();
  const connection = p.getByRole("article", { name: "BearFrame Monitor" });
  const still = "On, but not accepted here";
  await connection.getByText(still, { exact: true }).waitFor();
  for (const name of ["New connection", "New key…"])
    assert.equal(await button(name).count(), 0);
  for (const width of [1024, 390, 320, 1440]) {
    await p.setViewportSize({ width, height: 920 });
    assert(
      await p.evaluate(
        () => document.documentElement.scrollWidth <= innerWidth,
      ),
      "overflow " + width,
    );
  }
  // An agent, who cannot manage connections, reads the same.
  await p.route("**/api/v1/session", async (route) => {
    const response = await route.fetch();
    const session = await response.json();
    session.user.role = "agent";
    await route.fulfill({ response, json: session });
  });
  await p.goto(here.url);
  await button("Integrations").click();
  await p.getByText(still, { exact: true }).waitFor();
  assert.equal(await button("Retire…").count(), 0);
  await p.unroute("**/api/v1/session");
  // A key that may have leaked can be stopped here, so that it does not work on the next start with the file either.
  await integrations();
  await button("Turn off").click();
  await connection.getByText("Turned off", { exact: true }).waitFor();
  assert.equal(await button("Turn on").count(), 0);
  assert.equal(await button("Retire…").count(), 1);
  composeWith(forEvents, "up", "-d", "--wait", "door");
  assert.equal(await send(key), 401);
  // What Docker makes of the files, also with the one for this PC in between.
  const setting = (more) =>
    JSON.parse(composeWith(more, "config", "--format", "json")).services.server
      .environment.TicketWeave__EventsFromThisPc;
  if (existsSync(network))
    for (const before of [[], forEvents])
      assert.equal(setting([...before, "-f", network]), "false");
  assert.equal(setting([]), undefined);
  assert.deepEqual(errors, []);

  // Server and database reach each other and nothing else. The door reaches the server only.
  const closed = { internet: false, names: false, thisPc: false };
  assert.deepEqual(reach("server"), {
    ...closed,
    database: true,
    server: true,
  });
  assert.deepEqual(reach("db"), { ...closed, database: true, server: true });
  const door = reach("door");
  assert.deepEqual(
    [door.database, door.server, door.thisPc],
    [false, true, true], // The last one shows that the question works.
  );
  for (const service of ["server", "db", "door"]) {
    const facts = JSON.parse(
      docker("inspect", compose("ps", "-q", service).trim()),
    )[0];
    const ports = Object.values(facts.HostConfig.PortBindings ?? {}).flat();
    if (service === "door") {
      assert.deepEqual(facts.Mounts, []); // No secrets, no keys, no data.
      assert.deepEqual(
        ports.map((x) => x.HostIp),
        ["127.0.0.1"],
      );
    } else assert.deepEqual(ports, [], service);
  }

  const logs = compose("logs", "--no-color");
  for (const secret of [adminPassword, "PRIVATE KEY"])
    assert(!logs.includes(secret));
  console.log(
    "PASS: TLS 1.2 and 1.3 only, wrong name and unknown CA refused, no plain HTTP, certificate with a step in between, renewal while running, damaged file kept out, banner, no events without the file for this PC, server and database closed off, door without secrets",
  );
} catch (e) {
  if (process.env.SMOKE_VERBOSE)
    console.error(compose("logs", "--no-color", "--tail", "40"));
  throw e;
} finally {
  bait.close();
  await browser?.close();
  try {
    compose("down", "--volumes");
  } finally {
    rmSync(lab, { recursive: true, force: true });
  }
}
