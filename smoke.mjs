import { chromium } from "playwright";
import assert from "node:assert/strict";
// Another port, if a different project uses the usual one: npx vite --host 127.0.0.1 --port 5183 --strictPort
const url = `http://127.0.0.1:${process.env.DEMO_PORT ?? 5173}/`;
const browser = await chromium.launch({ channel: "msedge" });
try {
  const p = await browser.newPage({ reducedMotion: "reduce" });
  p.setDefaultTimeout(3000);
  const errors = [];
  p.on("pageerror", (e) => errors.push(e.message));
  p.on("console", (m) => {
    if (m.type() === "error") errors.push(m.text());
  });
  p.on("request", (r) => {
    if (!r.url().startsWith(url)) errors.push(r.url());
  });
  const loc = (s) => p.locator(s),
    txt = (s) => p.getByText(s, { exact: true }).first(),
    click = (s) => txt(s).click(),
    label = (s) => p.getByLabel(s, { exact: true }),
    choose = (s, v) => label(s).selectOption({ label: v }),
    nav = (s) => loc("aside button").filter({ hasText: s }).first().click(),
    rows = loc("tbody tr");
  const shot = async (n) => {
    await p.evaluate(() => document.fonts.ready);
    await p.screenshot({ path: "artifacts/" + n + ".png" });
  };
  const fit = async () =>
    assert(
      await p.evaluate(
        () => document.documentElement.scrollWidth <= innerWidth,
      ),
      "overflow " + p.viewportSize().width,
    );
  await p.goto(url);
  await rows.first().waitFor();
  assert.equal(await p.title(), "BearFrame Tickets");
  const brand = p.getByRole("img", { name: "BearFrame", exact: true });
  // The font and the license texts come from the project's own files.
  for (const weight of [400, 700])
    assert.equal(
      await p.evaluate(
        (w) =>
          document.fonts
            .load(w + " 16px 'Schibsted Grotesk'")
            .then((all) => all[0].status),
        weight,
      ),
      "loaded",
    );
  assert.match(
    await (await p.request.get(url + "THIRD_PARTY_NOTICES.md")).text(),
    /SIL OPEN FONT LICENSE.*Lucide.*Meta Platforms/s,
  );
  for (const width of [1440, 1280, 1024, 768, 390, 320]) {
    await p.setViewportSize({ width, height: 920 });
    await fit();
    assert.match(
      await brand.evaluate(async (img) => {
        await img.decode();
        return img.currentSrc;
      }),
      width > 760 && width <= 1180
        ? /\/brand\/bear\.svg$/
        : /\/brand\/bearframe-bear-color\.svg$/,
    );
    assert.equal(await rows.count(), 24);
    assert((await loc("td").allTextContents()).every((x) => x.trim()));
    // Only what the server has too. There is no e-mail.
    assert.deepEqual(
      [...new Set(await loc('td[data-label="Source"]').allInnerTexts())].map(
        (x) => x.trim().split(/\s+/).at(-1),
      ),
      ["Portal", "Manual"],
    );
    // The state of a ticket is no good or bad news, so it never gets a status mark.
    assert((await loc(".badge").count()) >= 24);
    assert.equal(await loc(".badge .mark").count(), 0);
    // The first option is the name of the filter.
    const cut = await loc(".toolbar select").evaluateAll(
      (all) =>
        all.filter((x) => {
          const s = getComputedStyle(x),
            pen = document.createElement("canvas").getContext("2d");
          pen.font = `${s.fontWeight} ${s.fontSize} ${s.fontFamily}`;
          const space =
            x.clientWidth -
            parseFloat(s.paddingLeft) -
            parseFloat(s.paddingRight);
          return pen.measureText(x.selectedOptions[0].text).width > space + 1;
        }).length,
    );
    assert.equal(cut, 0, "a filter is cut at " + width);
    assert(
      await loc(".toolbar .sort").evaluate((x) => {
        const select = x.querySelector("select"),
          text =
            select.getBoundingClientRect().left +
            parseFloat(getComputedStyle(select).paddingLeft);
        return x.querySelector("svg").getBoundingClientRect().right <= text;
      }),
      "the sort icon covers its text at " + width,
    );
    if (width === 1440) await shot("queue");
    await rows.first().click();
    await fit();
    assert.equal(await txt("Linked device").count(), 0);
    if (width === 1440) await shot("detail");
    await p.keyboard.press("Escape");
    await click("New ticket");
    await fit();
    assert(await label("Title").evaluate((x) => document.activeElement === x));
    // Every way out leads back to the button.
    for (const close of [
      () => p.keyboard.press("Escape"),
      () => click("Cancel"),
      () => label("Close").click(),
    ]) {
      if (!(await loc("dialog").count())) await click("New ticket");
      await close();
      await loc("dialog").waitFor({ state: "detached" });
      await p.waitForFunction(
        () => document.activeElement.textContent === "New ticket",
      );
    }
    if (width === 390) {
      // The open menu takes the focus, blocks the page behind it and gives the focus back.
      for (const close of [
        () => p.keyboard.press("Escape"),
        () => label("Close menu").click(),
        () => p.mouse.click(380, 460), // The page beside the menu.
      ]) {
        await label("Menu").click();
        assert(await loc("aside nav button:focus").count());
        assert(await loc("main[inert]").count());
        await close();
        await p.waitForFunction(() => !document.querySelector("main[inert]"));
        await p.waitForFunction(
          () => document.activeElement.ariaLabel === "Menu",
        );
      }
      await label("Menu").click();
      await nav("My queue");
      assert.equal(await rows.count(), 7);
      await label("Menu").click();
      await nav("All tickets");
    }
  }
  // The narrow sidebar has a button that opens the full one. The demo has no account, so this page gets a made-up one.
  const q = await browser.newPage({ reducedMotion: "reduce" });
  q.setDefaultTimeout(3000);
  q.on("pageerror", (e) => errors.push(e.message));
  let requester = false,
    changed = 0;
  await q.route("**/demo.ts*", async (r) => {
    const response = await r.fetch();
    let body = await response.text();
    for (const [from, to] of [
      [
        /\bapi: false,/,
        "$& changePassword: async () => {}, signOut: () => { document.title = 'Signed out'; },",
      ],
      // Signing out fails here, and the page says so.
      [
        /\bproblem: ""/,
        "problem: document.title === 'Signed out' ? 'Made-up failure' : ''",
      ],
      ...(requester
        ? [
            [/\bstaff: true/, "staff: false"],
            [/\brole: "Demo agent"/, 'role: "Requester"'],
          ]
        : []),
    ]) {
      if (from.test(body)) changed++;
      body = body.replace(from, to);
    }
    await r.fulfill({ response, body });
  });
  const side = (s) => q.locator("aside").getByText(s, { exact: true }),
    menu = q.getByLabel("Menu", { exact: true }),
    /** Whether these are really drawn, and not only there for screen readers. */
    drawn = (s) =>
      q
        .locator(s)
        .evaluateAll(
          (all) =>
            all.length > 0 &&
            all.every(
              (x) =>
                x.clientWidth > 10 && getComputedStyle(x).clipPath === "none",
            ),
        ),
    focused = async (s) => {
      await q.waitForFunction((s) => document.activeElement.matches(s), s);
      assert.equal(await q.locator("main[inert]").count(), 0);
      assert.equal(await q.locator("aside.visible").count(), 0);
    },
    words = "aside nav button > span, .pair button > span, .apps button > span";
  for (const [width, forcedColors] of [
    [1180, null],
    [1024, null],
    [768, null],
    [761, null],
    [1024, "active"],
  ]) {
    const at = `${width} px${forcedColors ? " in high contrast" : ""}`;
    await q.emulateMedia({ forcedColors });
    await q.setViewportSize({ width, height: 920 });
    await q.goto(url);
    await q.locator("tbody tr").first().waitFor();
    assert.equal(changed, 2);
    changed = 0;
    // Closed: icons, and who is signed in only as a title.
    const narrow = async () => {
      assert.equal((await q.locator("aside").boundingBox()).width, 72, at);
      assert(!(await drawn(".profile div")), at);
      assert.equal(
        await q.locator(".profile").getAttribute("title"),
        "Alex Morgan, Demo agent",
      );
      assert(!(await q.getByLabel("Close menu", { exact: true }).isVisible()));
    };
    await narrow();
    for (const [open, close] of [
      [() => menu.click(), () => q.keyboard.press("Escape")],
      [
        () => menu.press("Enter"),
        async () => {
          // Wherever the focus is.
          await q.evaluate(() => document.activeElement.blur());
          await q.keyboard.press("Escape");
        },
      ],
      [
        () => menu.press("Space"),
        () => q.getByLabel("Close menu", { exact: true }).press("Enter"),
      ],
      [() => menu.click(), () => q.mouse.click(width - 60, 460)],
    ]) {
      assert.equal(await menu.getAttribute("aria-expanded"), "false");
      await open();
      await q.waitForFunction(() =>
        document.activeElement.matches("aside nav button"),
      );
      assert.equal(await q.locator("main[inert]").count(), 1);
      assert.equal((await q.locator("aside").boundingBox()).width, 300, at);
      assert(await drawn(".profile div"), at);
      assert(await drawn(words), at);
      assert.equal(
        await q.locator(".profile div").innerText(),
        "Alex Morgan\nDemo agent",
      );
      for (const s of ["Demo agent", "Password", "Sign out"])
        assert(await side(s).isVisible(), `${s} at ${at}`);
      if (forcedColors)
        for (const name of ["Menu", "Close menu"])
          assert.equal(
            await q
              .getByLabel(name, { exact: true })
              .evaluate((x) => getComputedStyle(x).borderStyle),
            "solid",
          );
      if (forcedColors)
        assert.equal(
          await q
            .locator("aside [aria-current]")
            .evaluate((x) => getComputedStyle(x).outlineStyle),
          "solid",
        );
      assert(
        await q.evaluate(
          () => document.documentElement.scrollWidth <= innerWidth,
        ),
      );
      await close();
      await focused("[aria-label=Menu]");
      await narrow();
    }
    // The focus shows on the button.
    await menu.focus();
    await q.keyboard.press("Shift+Tab");
    await q.keyboard.press("Tab");
    assert.equal(
      await menu.evaluate(
        (x) => x.matches(":focus-visible") && getComputedStyle(x).outlineStyle,
      ),
      "solid",
      at,
    );
    // Every page closes the menu, also the one that is already there.
    for (const s of ["My queue", "My queue", "All tickets"]) {
      await menu.click();
      await side(s).click();
      await focused("main");
      assert.match(await q.locator("h1").innerText(), new RegExp("^" + s));
    }
    await menu.click();
    await side("Password").click();
    await q.getByLabel("Current password").waitFor();
    assert.equal(await q.locator("aside.visible").count(), 0);
    await q.keyboard.press("Escape");
    await q.locator("dialog").waitFor({ state: "detached" });
    await focused("[aria-label=Menu]");
    await menu.click();
    await side("Sign out").click();
    assert.equal(await q.title(), "Signed out");
    // The menu does not hide why it failed.
    await focused("main");
    await q.getByRole("alert").getByText("Made-up failure").waitFor();
  }
  await q.emulateMedia({ forcedColors: null });
  // A message in the open menu covers nothing there, and closing the menu keeps it.
  for (const [width, height] of [
    [1024, 920],
    [768, 560],
    [390, 844],
    [320, 568],
  ]) {
    await q.setViewportSize({ width, height });
    await q.goto(url);
    await menu.click();
    for (const app of ["Endpoint", "Monitor", "Security", "Remote"]) {
      await q.locator(".apps button").filter({ hasText: app }).click();
      await q.locator(".note-bar").filter({ hasText: app }).waitFor();
      assert.deepEqual(
        await q.evaluate(() =>
          [
            ...document.querySelectorAll(
              ".apps button, .profile div, .note-bar span",
            ),
          ]
            .filter((x) => {
              const { x: left, y, width, height } = x.getBoundingClientRect();
              return !x.contains(
                document.elementFromPoint(left + width / 2, y + height / 2),
              );
            })
            .map((x) => x.textContent),
        ),
        [],
        `covered at ${width} x ${height} px`,
      );
    }
    await q.keyboard.press("Escape");
    await focused("[aria-label=Menu]");
    assert.match(await q.locator(".note-bar").innerText(), /^Remote is/);
  }
  // A wide window has the full sidebar, so an open menu must not leave the page blocked.
  await q.setViewportSize({ width: 1024, height: 920 });
  await menu.click();
  await q.setViewportSize({ width: 1440, height: 920 });
  await q.locator("main[inert]").waitFor({ state: "detached" });
  assert(await drawn(".profile div"));
  assert(!(await menu.isVisible()));
  // The focus is not lost with the buttons that a wide window does not have. On another one it stays.
  for (const [open, name, then] of [
    [true, "Close menu", "main"],
    [false, "Menu", "main"],
    [true, "Change password", "[aria-label='Change password']"],
  ]) {
    await q.setViewportSize({ width: 1024, height: 920 });
    if (open) await menu.click();
    await q.getByLabel(name, { exact: true }).focus();
    await q.setViewportSize({ width: 1440, height: 920 });
    await q.locator("main[inert]").waitFor({ state: "detached" });
    // The page looks after the focus one frame later.
    await q.evaluate(
      () =>
        new Promise((r) =>
          requestAnimationFrame(() => requestAnimationFrame(r)),
        ),
    );
    await focused(then);
  }
  // The dialog for the password gives the focus back to its button, and the page stays where it is.
  const password = q.locator("aside").getByLabel("Change password");
  for (const width of [1440, 1181, 1180, 1024, 761]) {
    await q.setViewportSize({ width, height: 500 });
    await q.evaluate(() => window.scrollTo(0, 600));
    await password.click();
    await q.getByLabel("Current password").waitFor();
    await q.keyboard.press("Escape");
    await q.locator("dialog").waitFor({ state: "detached" });
    await focused("[aria-label='Change password']");
    assert.equal(await q.evaluate(() => scrollY), 600, "jumped at " + width);
  }
  // On a phone that button is in the menu. The same if the window became so narrow meanwhile.
  await password.click();
  await q.setViewportSize({ width: 390, height: 920 });
  await q.keyboard.press("Escape");
  await focused("[aria-label=Menu]");
  await menu.click();
  await password.click();
  await q.keyboard.press("Escape");
  await focused("[aria-label=Menu]");
  // Requesters have fewer pages, and the same account.
  requester = true;
  for (const width of [1024, 390]) {
    changed = 0;
    await q.setViewportSize({ width, height: 920 });
    await q.goto(url);
    await q.locator("tbody tr").first().waitFor();
    assert.equal(changed, 4);
    await menu.click();
    assert.deepEqual(
      await q
        .locator("aside :is(nav, .bottom > button, .pair) span")
        .allInnerTexts(),
      [
        ...["Overview", "My requests", "Open", "Waiting", "Resolved"],
        ...["Password", "Sign out"],
      ],
    );
    assert.equal(
      await q.locator(".profile div").innerText(),
      "Alex Morgan\nRequester",
    );
    await side("My requests").click();
    await focused("main");
    assert.match(await q.locator("h1").innerText(), /^My requests/);
  }
  await q.close();
  await p.setViewportSize({ width: 1440, height: 920 });
  // High contrast: every text can be read, and the focus is visible on the chosen tab as well.
  await p.emulateMedia({ forcedColors: "active" });
  await rows.first().click();
  await label("Comment").focus();
  const looks = () =>
    loc('.tabs [aria-pressed="true"]').evaluate((x) => {
      const s = getComputedStyle(x);
      return [s.outlineStyle, s.outlineWidth, s.outlineColor].join();
    });
  for (const tab of ["Public reply", "Internal note"]) {
    await click(tab);
    await label("Comment").focus();
    const without = await looks();
    await p.keyboard.press("Shift+Tab");
    if (tab === "Public reply") await p.keyboard.press("Shift+Tab");
    assert(
      await loc('.tabs [aria-pressed="true"]').evaluate(
        (x) => x === document.activeElement,
      ),
    );
    assert.notEqual(await looks(), without, "no visible focus on " + tab);
    // The browser puts Canvas behind every text there.
    const hidden = await p.evaluate(() => {
      const probe = document.body.appendChild(document.createElement("i"));
      probe.style.color = "Canvas";
      const { color } = getComputedStyle(probe);
      probe.remove();
      return [...document.querySelectorAll("body *")]
        .filter(
          (x) => x.innerText?.trim() && getComputedStyle(x).color === color,
        )
        .map((x) => x.outerHTML.slice(0, 80));
    });
    assert.deepEqual(hidden, [], "invisible text in high contrast");
  }
  await click("Public reply");
  await p.keyboard.press("Escape");
  await p.emulateMedia({ forcedColors: null });
  await p.keyboard.press("/");
  const search = label("Search tickets");
  assert(await search.evaluate((x) => x === document.activeElement));
  for (const q of ["TK-1048", "Lena Park", "vpn"]) {
    await search.fill(q);
    assert((await rows.first().innerText()).includes("TK-1048"));
  }
  await search.fill("nothing-matches");
  await loc(".empty").waitFor();
  await loc(".empty-ticket-bear").evaluate((img) => img.decode());
  await click("Clear filters");
  for (const [k, v] of Object.entries({
    Status: "Open",
    Priority: "Urgent",
    Assignee: "Unassigned",
    Type: "Incident",
  })) {
    await choose(k, v);
    assert((await rows.count()) > 0);
  }
  await click("Clear filters");
  await choose("Sort by", "Subject");
  assert((await rows.first().innerText()).includes("Add calendar"));
  await click("New ticket");
  await click("Create ticket");
  assert(await loc("form:invalid").count());
  await label("Title").fill("Display <test>");
  await label("Requester").fill("Casey Demo");
  await label("Description").fill("Check cable");
  await click("Create ticket");
  assert((await rows.first().innerText()).includes("TK-1049"));
  await p.waitForFunction(() => document.activeElement.matches("main"));
  await search.fill("Casey");
  assert.equal(await rows.count(), 1);
  await loc("td button").press("Enter");
  await choose("Assignee", "Alex Morgan");
  await choose("Priority", "High");
  await choose("Status", "In progress");
  await click("Internal note");
  await label("Comment").fill("<b>private</b>");
  await click("Public reply");
  assert.equal(await label("Comment").inputValue(), "");
  await label("Comment").fill("Testing");
  await click("Add reply");
  const surface = () =>
    loc(".talk .panel")
      .first()
      .evaluate((x) => {
        const s = getComputedStyle(x);
        return [s.backgroundColor, s.outlineStyle].join();
      });
  const reply = await surface();
  await click("Internal note");
  assert.notEqual(await surface(), reply); // Never to be mistaken for a reply.
  await click("Add note");
  assert.match(
    await loc(".event.note").innerText(),
    /Internal note.*<b>private<\/b>/s,
  );
  assert.match(
    await loc(".event").nth(1).innerText(),
    /Public reply.*Testing/s,
  );
  await click("Resolve ticket");
  await nav("Overview");
  assert.equal(await loc(".metrics b").last().innerText(), "6");
  await loc(".activity").first().click();
  await click("Reopen");
  await nav("Overview");
  assert.equal(await loc(".metrics b").last().innerText(), "5");
  await nav("Integrations");
  assert.equal(await loc("[aria-checked=false]").count(), 3);
  for (const name of ["Endpoint", "Remote", "Monitor"])
    await label(name).click();
  await click("Simulate alert");
  await click("Device details");
  await click("Remote preview");
  await txt("Simulation only · No session started.").waitFor();
  await shot("integration");
  await nav("Integrations");
  await click("Simulate alert");
  await nav("Integrations");
  await click("Simulate app request");
  await nav("Integrations");
  for (const name of ["Endpoint", "Remote", "Monitor"])
    await label(name).click();
  await nav("All tickets");
  assert.equal(await rows.count(), 27);
  await rows.first().click();
  assert.equal(await txt("Linked device").count(), 0);
  await click("Resolve ticket");
  await click("Reopen");
  // The other apps are only shown, and a click says so.
  for (const app of ["Endpoint", "Monitor", "Security", "Remote"]) {
    await loc(".apps button").filter({ hasText: app }).click();
    await txt(
      app +
        " is a separate app. This one has no link to it, so nothing was opened.",
    ).waitFor();
    assert.equal(p.url(), url);
  }
  await p.reload();
  await rows.first().waitFor();
  assert.equal(await rows.count(), 24);
  assert.deepEqual(errors, []);
  console.log(
    "PASS: Edge, 6 widths, font and licenses, phone menu, narrow sidebar with its menu, focus after dialogs, menu of a requester, other apps, queue, create, timeline, counts, integrations, reset, no console errors or external requests",
  );
} finally {
  await browser.close();
}
