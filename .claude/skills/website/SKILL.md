---
name: website
description: RoeSnip's public GitHub Pages site in docs/ and the README pictures - "better seo", "shows up when people google", "the website", "download button", "auto detect the right download", "preview images", "screenshots for the readme", "add a guide page". Where it lives, how to add a page, take pictures safely, publish and check it, and the traps.
---
# website
https://roe69.github.io/roesnip/ serves `docs` from `main`. A push publishes nothing by itself: `.github/workflows/pages.yml`
("Website") publishes daily when `docs/` differs from what is live, or at once with
`gh workflow run pages.yml -R roe69/roesnip --ref main`. `main` needs a pull request (0 approvals).

| What | Path |
|---|---|
| Website / SEO (https://roe69.github.io/roesnip/: GitHub Pages serves `docs/` on `main`, published by the Website workflow daily or by dispatch; static HTML, one folder per search-intent guide, each with its own title, description, canonical and FAQ JSON-LD; a new page goes in `sitemap.xml` and every page's nav; competitor facts are checked before they are written; repo homepage + topics via `gh repo edit`, max 20 topics) | `docs/index.html`, `docs/style.css`, `docs/sitemap.xml`, `docs/<guide>/index.html` |
| Site download button (a vanilla-JS port of the `InstallerPicker` + `MacInstallCommand`: detects OS and CPU, menu of every build, a Mac gets the one-line Terminal install; every `.downloads[data-download]` block keeps plain links as the no-script / phone fallback, `data-os` pins the per-OS pages; its `BUILDS` file names must match the release asset names; test with Playwright under Mac / Windows / Linux user agents) | `docs/download.js`, `docs/os-icons.svg`, `.dl-*` in `docs/style.css` |
| Site / README pictures (Rule: never show anyone's real desktop or PC) - take them in a sandbox, never from the resident: `apt download xvfb` + `dpkg-deb -x` (no root), a copy of the AppImage unpacked with `--appimage-extract` (FUSE does not work in a user namespace), then `bwrap --ro-bind / / --dev /dev --proc /proc --tmpfs /tmp --tmpfs /run/user/<uid> --tmpfs $HOME --tmpfs /mnt --bind <scratch> /tmp/work --unshare-net --unshare-ipc --unshare-pid --die-with-parent`; inside: own `HOME`/`TMPDIR`/`XDG_RUNTIME_DIR`, `XDG_SESSION_TYPE=x11`, unset `WAYLAND_DISPLAY` `DBUS_SESSION_BUS_ADDRESS` `XDG_CURRENT_DESKTOP`, software GL (`__EGL_VENDOR_LIBRARY_FILENAMES=/usr/share/glvnd/egl_vendor.d/50_mesa.json __GLX_VENDOR_LIBRARY_NAME=mesa LIBGL_ALWAYS_SOFTWARE=1`, else Xvfb aborts in the NVIDIA EGL), `Xvfb :N -screen 0 1280x720x24`, a GTK3 window with a generated wallpaper, `usr/bin/RoeSnip --automation`, then `--auto trigger`, `select`, `screenshot` (no window manager needed). The log must say `no resident found ... becoming the resident`. No automation command draws annotations. | `docs/screenshot.png` |

## Recipes
- **New page**: copy a sibling folder. Own title, meta description, canonical, og tags and FAQPage JSON-LD; add it to the
  sitemap, the nav of every page and a card on the home page. Only claims the README or the app back up.
- **Verify**: serve `docs/` with `python3 -m http.server` on 127.0.0.1 and screenshot it with Playwright: default user agent
  with the menu open, and a Mac Safari one for the Terminal command. After the merge dispatch the Website workflow, watch
  it, then `curl` each URL for 200.

## Traps
- Changed the stylesheet or a script: bump `?v=N` on every page's link and script tag. Pages caches assets for 10 minutes,
  and a new script on the old stylesheet drew full-width icons; icons carry width and height attributes for that reason.
- Colours come from the app's theme (`src/RoeSnip/Theme/RoeSnipTheme.xaml`: accent #FF6B35 on #0E0E11 / #18181D), never an
  invented palette. `docs/icon.svg` mirrors `src/RoeSnip/Assets/roesnip.svg`, the source of both roesnip.ico copies (PNG
  frame at 256, 32-bit DIB frames below).
- The download menu is one flat list (no per-OS headers), no per-OS links in the top nav, no glows, gradient trims or accent
  stripes. "Clicks", not "taps". 7-bit ASCII, no HTML entities.
- The Mac one-line install is unverified on a real Mac; the app name inside the .dmg must match `APP` in `docs/download.js`.
- Google lists the site only once it is in Search Console with its sitemap (the owner's account).

## Keep this current
If you had to search for something this skill should have told you, or found a line here wrong, fix it in the same commit
as your change. One line per fact: paths, steps, traps - no history.
