// A throwaway sign-in server for smoke-entra.mjs. It answers like Entra ID where TicketWeave looks, but asks for no
// password: whoever is clicked is signed in. Made-up people only. Never use it for anything real.
import { createServer } from "node:http";
import { createHash, generateKeyPairSync, randomUUID, sign } from "node:crypto";
import { readFileSync } from "node:fs";

const port = 7475,
  base = `http://signin.lab.example:${port}/v2.0`,
  tenant = process.env.TENANT,
  client = process.env.CLIENT,
  domain = process.env.DOMAIN,
  back = process.env.RETURN_TO,
  secret = readFileSync("/run/secrets/entra-client.secret", "utf8").trim();
const person = (n, name, claims) => [
  String(n),
  {
    oid: `33333333-0000-0000-0000-00000000000${n}`,
    name,
    preferred_username: name.toLowerCase().replace(" ", ".") + "@lab.example",
    ...claims,
  },
];
const people = new Map([
  person(1, "Alex Morgan", { roles: ["Agent"] }),
  person(2, "Lena Park", {
    roles: ["Requester"],
    onprem_sid: domain + "-1001",
  }),
  person(3, "Gale Norole", {}),
  person(4, "Una Known", { roles: ["Agent"], onprem_sid: domain + "-1999" }),
]);
const { privateKey, publicKey } = generateKeyPairSync("rsa", {
  modulusLength: 2048,
});
const codes = new Map();
const part = (x) => Buffer.from(JSON.stringify(x)).toString("base64url");
const escape = (s) =>
  String(s).replace(/[&<>"]/g, (c) => `&#${c.charCodeAt(0)};`);

createServer(async (request, response) => {
  const url = new URL(request.url, base);
  const json = (value, status = 200) => {
    response.writeHead(status, { "Content-Type": "application/json" });
    response.end(JSON.stringify(value));
  };
  const ask = Object.fromEntries(url.searchParams);
  switch (url.pathname) {
    case "/v2.0/.well-known/openid-configuration":
      return json({
        issuer: base,
        authorization_endpoint: base + "/authorize",
        token_endpoint: base + "/token",
        jwks_uri: base + "/keys",
        response_types_supported: ["code"],
        id_token_signing_alg_values_supported: ["RS256"],
      });
    case "/v2.0/keys":
      return json({
        keys: [
          {
            ...publicKey.export({ format: "jwk" }),
            use: "sig",
            kid: "test",
            alg: "RS256",
          },
        ],
      });
    case "/v2.0/authorize": {
      if (ask.redirect_uri !== back || ask.client_id !== client)
        return json({ error: "invalid_request" }, 400);
      // Like the real one: whoever is signed in already goes straight through, unless the app wants to be asked.
      const known = /who=(\d)/.exec(request.headers.cookie ?? "")?.[1];
      const who = ask.who ?? (ask.prompt || ask.choose ? undefined : known);
      if (!who) {
        response.writeHead(200, { "Content-Type": "text/html" });
        const link = (more) =>
          escape("?" + new URLSearchParams({ ...ask, ...more }));
        return response.end(
          `<!doctype html><title>Test sign-in</title><h1>Test sign-in</h1><p>Not Microsoft.</p><ul>${[
            ...people,
          ]
            .map(
              ([n, p]) =>
                `<li><a href="${link({ who: n })}">${escape(p.name)}</a>`,
            )
            .join("")}<li><a href="${link({ who: "0" })}">Cancel</a></ul>`,
        );
      }
      const answer = new URL(back);
      answer.searchParams.set("state", ask.state);
      if (who === "0") answer.searchParams.set("error", "access_denied");
      else {
        const code = randomUUID();
        codes.set(code, { ...ask, who });
        answer.searchParams.set("code", code);
      }
      response.writeHead(302, {
        Location: answer.href,
        ...(who !== "0" && { "Set-Cookie": `who=${who}; HttpOnly; Path=/` }),
      });
      return response.end();
    }
    case "/v2.0/token": {
      let body = "";
      for await (const chunk of request) body += chunk;
      const form = new URLSearchParams(body),
        asked = codes.get(form.get("code"));
      codes.delete(form.get("code"));
      const proof = createHash("sha256")
        .update(form.get("code_verifier") ?? "")
        .digest("base64url");
      if (
        !asked ||
        form.get("client_secret") !== secret ||
        form.get("redirect_uri") !== back ||
        proof !== asked.code_challenge
      )
        return json({ error: "invalid_grant" }, 400);
      const now = Math.floor(Date.now() / 1000);
      const text =
        part({ alg: "RS256", typ: "JWT", kid: "test" }) +
        "." +
        part({
          iss: base,
          aud: client,
          tid: tenant,
          sub: "pairwise-" + asked.who,
          iat: now,
          nbf: now,
          exp: now + 3600,
          nonce: asked.nonce,
          ...people.get(asked.who),
        });
      const signature = sign("sha256", Buffer.from(text), privateKey);
      return json({
        id_token: text + "." + signature.toString("base64url"),
        access_token: "not-for-us",
        token_type: "Bearer",
        expires_in: 3600,
      });
    }
    default:
      return json({ error: "not_found" }, 404);
  }
}).listen(port);
process.on("SIGTERM", () => process.exit());
