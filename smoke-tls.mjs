// What the browser tests share when they run over HTTPS (--https). The name is known to this process and to the test
// browser only. Neither the hosts file nor the trusted certificates of this PC are touched.
import dns from "node:dns";
import https from "node:https";
import http from "node:http";
import { mkdirSync, readFileSync } from "node:fs";
import { join } from "node:path";

export const secure = process.argv.includes("--https");
export const host = "tickets.lab.test";
/** The same setting as in backend/compose.yaml, for a test that must not replace the usual image. */
export const serverImage = process.env.TW_IMAGE ?? "ticketweave-server:lab";

/** Playwright sends some requests itself, and asks Node for the address. */
export function knowName() {
  const real = dns.lookup;
  dns.lookup = (name, options, done) => {
    if (typeof options === "function") [options, done] = [{}, options];
    if (name !== host) return real(name, options, done);
    if (options?.all) done(null, [{ address: "127.0.0.1", family: 4 }]);
    else done(null, "127.0.0.1", 4);
  };
  const promised = dns.promises.lookup;
  dns.promises.lookup = async (name, options) =>
    name !== host
      ? promised(name, options)
      : options?.all
        ? [{ address: "127.0.0.1", family: 4 }]
        : { address: "127.0.0.1", family: 4 };
}

export function site(port, lab) {
  if (secure) knowName();
  return {
    url: secure ? `https://${host}:${port}` : `http://127.0.0.1:${port}`,
    files: secure ? ["-f", "backend/compose.https.yaml"] : [],
    env: secure ? { TW_TLS_DIR: join(lab, "tls"), TW_CERT_POLL: "1" } : {},
    cookie: (secure ? "__Host-" : "") + "ticketweave-session",
    /** The browser does not check the certificate here. smoke-https.mjs does, against the lab CA. */
    context: secure ? { ignoreHTTPSErrors: true } : {},
    launch: (...more) => ({
      channel: "msedge",
      args: [
        `--host-resolver-rules=${[...(secure ? [`MAP ${host} 127.0.0.1`] : []), ...more].join(",")}`,
      ],
    }),
    certificate(docker) {
      if (!secure) return;
      for (const folder of ["ca", "tls"])
        mkdirSync(join(lab, folder), { recursive: true });
      docker(
        ...["run", "--rm", "--network", "none"],
        ...["-v", `${join(lab, "ca")}:/ca`, "-v", `${join(lab, "tls")}:/tls`],
        ...[serverImage, "lab-certificate", host, "/ca", "/tls"],
      );
    },
    /** Asks like a program that trusts the lab CA and nothing else. Never throws, never hangs. */
    ask: ({ method = "GET", path, headers, body, timeout = 2000 }) =>
      new Promise((done) => {
        const request = (secure ? https : http).request(
          {
            host: "127.0.0.1",
            port,
            method,
            path,
            timeout,
            agent: false,
            headers: { ...headers, ...(secure && { Host: host }) },
            ...(secure && {
              servername: host,
              ca: readFileSync(join(lab, "ca", "ca.crt")),
            }),
          },
          async (r) => {
            let text = "";
            try {
              for await (const part of r.setEncoding("utf8")) text += part;
            } catch {} // Broken off. What there is says enough.
            done({ status: r.statusCode, headers: r.headers, text });
          },
        );
        request.on("timeout", () => request.destroy());
        request.on("error", () => done({ status: 0 }));
        request.end(body);
      }),
    async ready() {
      return (await this.ask({ path: "/health/ready" })).status === 200;
    },
  };
}
