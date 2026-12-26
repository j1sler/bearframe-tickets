# The name and the bear

**The code is under the [MIT license](LICENSE). The name BearFrame, the bear and the app icons are not.** All rights to them are reserved by the maintainer, [j1sler](https://github.com/j1sler).

These files are meant, and every picture that shows them:

- `public/brand/bear.svg`
- `public/brand/bear-navy.svg`
- `public/brand/bear-tickets.svg`
- `public/brand/bearframe-bear-color.svg`
- `public/brand/bearframe-bear-navy.svg`
- `public/brand/endpoint-mark.svg`
- `public/brand/monitor-mark.svg`
- `public/brand/remote-mark.svg`
- `public/brand/security-mark.svg`
- `public/brand/tickets-mark.svg`
- `mark.svg`, the icon of the browser tab
- `public/apple-touch-icon.png`
- The pictures in `docs/images`

## Fine without asking

- Use the unchanged program with its name and logo, and pass it on unchanged
- Change it for yourself, as long as you do not publish the result with the name or the bear
- Fork it on GitHub to send a pull request, with the name and the logo still in it
- Write about it, show screenshots and link to it
- Say "made for BearFrame Tickets" or "a fork of BearFrame Tickets", if that is true

## Please do not

- Publish a changed version under the name BearFrame or with the bear
- Make something look as if it came from this project or was approved by it

For anything else, please [ask in an issue](https://github.com/j1sler/bearframe-tickets/issues/new/choose).

## If you publish a fork

You are welcome to. It needs a name and a logo of its own:

1. **Replace the files in the list above.** Keep the file names, then no code has to change. The logos `bearframe-bear-color.svg` and `bearframe-bear-navy.svg` are 569 wide and 104 high, `bear.svg`, `bear-navy.svg` and `bear-tickets.svg` are 96 to 102. The other SVG files are square, and the touch icon has 180 x 180 pixels.
2. **Replace the name.** `git grep -n -i bearframe` shows every place. Only the copyright line in `LICENSE` has to stay. The title is in `index.html`. The text for screen readers is in `main.tsx` and `ui.tsx`. The tests `smoke.mjs` and `smoke-api.mjs` look for the name too. `bearframe` in the names and addresses of the files above can stay.
3. **Keep** the text of the [license](LICENSE) and the notices of other people's work.

The font Schibsted Grotesk is not ours. It keeps its own license, the SIL Open Font License. The text is in the [notices of the page](public/THIRD_PARTY_NOTICES.md).

This page says in plain words what the maintainer wants. It is no legal advice, and it does not claim that anything here is a registered trademark.
