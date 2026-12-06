"""Drives a real Chrome through 24bit's Cloudflare Turnstile and holds the clearance.

Talks newline-delimited JSON on stdin/stdout so the app can treat it as a pipe. The
challenge is a Turnstile checkbox that never auto-completes under automation, so this
navigates, waits for the widget skeleton and clicks the box itself; unlike a plain
WebView2 the patched CDP here is not detected, and the clearance then lasts.
"""

import asyncio
import json
import os
import random
import sys
import time

from patchright.async_api import async_playwright

TRACE = os.environ.get("STILLWAVE_BIT24_TRACE")


def trace(message):
    """Opt-in breadcrumb trail, off unless STILLWAVE_BIT24_TRACE names a file.

    The bridge is a pipe: when a call stalls there is no way to tell which await is holding
    it, so this writes the step sequence out where the app's own log cannot see it.
    """
    if not TRACE:
        return
    try:
        with open(TRACE, "a", encoding="utf-8") as handle:
            handle.write(time.strftime("%H:%M:%S") + "  " + message + "\n")
    except Exception:
        pass

ORIGIN = "https://www.24bit.net"
CHROME_CANDIDATES = [
    r"C:\Program Files\Google\Chrome\Application\chrome.exe",
    r"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
]


def _local_appdata():
    """The profile has to sit under whoever is actually running the app.

    This used to be a literal C:\\Users\\bilal\\... path, so the bridge only worked on the
    author's machine. Everywhere else Chrome was handed a directory it could not create and
    start() stalled until the caller gave up, which surfaced as a generic network error.
    """
    base = os.environ.get("LOCALAPPDATA")
    if not base:
        base = os.path.join(os.path.expanduser("~"), "AppData", "Local")
    return base


PROFILE = os.path.join(_local_appdata(), "Stillwave", "chrome-profile")

VIEW_W, VIEW_H = 1000, 700


def note(message):
    """One line of lifecycle detail on stderr.

    The app pumps this stream into its own log, so a bridge that cannot start explains
    itself instead of just going quiet. Keep it to a line per event: this runs per launch.
    """
    try:
        sys.stderr.write("[bridge] " + message + "\n")
        sys.stderr.flush()
    except Exception:
        pass


def out(payload):
    # ASCII only, so a stdout decoder misconfigured for the console cannot stall a reply
    # (ensure_ascii also keeps wide titles intact when Chrome hands them back).
    sys.stdout.write(json.dumps(payload, ensure_ascii=True) + "\n")
    sys.stdout.flush()


def find_chrome():
    import os
    for path in CHROME_CANDIDATES:
        if os.path.exists(path):
            return path
    local = os.path.join(os.environ.get("LOCALAPPDATA", ""), r"Google\Chrome\Application\chrome.exe")
    return local if os.path.exists(local) else None


class Driver:
    def __init__(self):
        self.play = None
        self.ctx = None
        self.page = None

    async def start(self):
        # A second start must not relaunch: the profile is already owned by this context and
        # Chrome answers with "Opening in existing browser session" instead of a new window.
        if self.ctx is not None:
            await self.ensure()
            return

        exe = find_chrome()
        if exe is None:
            note("chrome not found; looked in " + " | ".join(CHROME_CANDIDATES))
            raise RuntimeError("Google Chrome was not found. Install Chrome and try again.")
        note("chrome " + exe)

        try:
            os.makedirs(PROFILE, exist_ok=True)
        except OSError as error:
            note("profile unusable: " + PROFILE + " (" + str(error)[:120] + ")")
            raise RuntimeError("Stillwave could not create its Chrome profile at "
                               + PROFILE + " (" + str(error)[:120] + ")")
        note("profile " + PROFILE)

        self.play = await async_playwright().start()
        # The window is parked far off-screen. Headless would be nicer, but Cloudflare never
        # settles a headless session here: the checkbox paints, the click earns a cookie, and
        # the challenge still loops with every fetch refused. A real off-screen window clears
        # in about five seconds.
        args = [
            "--no-first-run",
            "--no-default-browser-check",
            "--window-position=-32000,-32000",
            "--lang=en-US",
            "--disable-features=CalculateNativeWinOcclusion",
        ]
        try:
            self.ctx = await self.play.chromium.launch_persistent_context(
                user_data_dir=PROFILE,
                executable_path=exe,
                headless=False,
                channel="chrome",
                viewport={"width": VIEW_W, "height": VIEW_H},
                args=args,
            )
        except Exception as first:
            # A leftover Chrome from a crashed session still owns the profile. Try once more,
            # then fall back to a throwaway profile: a second challenge is cheaper than a
            # session that cannot start at all.
            note("launch failed: " + type(first).__name__ + " " + str(first)[:140])
            await asyncio.sleep(1.5)
            try:
                self.ctx = await self.play.chromium.launch_persistent_context(
                    user_data_dir=PROFILE,
                    executable_path=exe,
                    headless=False,
                    channel="chrome",
                    viewport={"width": VIEW_W, "height": VIEW_H},
                    args=args,
                )
            except Exception as second:
                note("retry failed, using a throwaway profile: " + type(second).__name__
                     + " " + str(second)[:140])
                self.ctx = await self.play.chromium.launch_persistent_context(
                    user_data_dir=PROFILE + "-" + str(os.getpid()),
                    executable_path=exe,
                    headless=False,
                    channel="chrome",
                    viewport={"width": VIEW_W, "height": VIEW_H},
                    args=args,
                )
        note("chrome launched")
        pages = self.ctx.pages
        self.page = pages[0] if pages else await self.ctx.new_page()
        self.page.set_default_timeout(90000)

    async def cookies(self):
        return {c["name"]: c["value"] for c in await self.ctx.cookies(ORIGIN)}

    async def cleared(self):
        return "cf_clearance" in await self.cookies()

    async def nav(self, url=None):
        """The host resets the first connection often, so retry rather than fail."""
        target = url or (ORIGIN + "/")
        last = None
        for attempt in range(8):
            try:
                trace("nav attempt %d %s" % (attempt, target[-40:]))
                await self.page.goto(target, wait_until="domcontentloaded", timeout=40000)
                if "chrome-error" not in self.page.url:
                    trace("nav ok " + self.page.url[-40:])
                    return True
            except Exception as error:
                last = error
                trace("nav failed: " + type(error).__name__ + " " + str(error)[:100])
            await self.page.wait_for_timeout(1200)
        if last:
            raise last
        return False

    async def solve(self, budget=50):
        """Click the Turnstile box until the site's own document replaces the interstitial.

        Success is judged by the document, never by the cookie: a cf_clearance left in the
        profile by an earlier session is still there after Cloudflare has decided to challenge
        again, and trusting it meant this returned success while the page stayed stuck on
        "Just a moment..." forever.
        """
        started = time.time()
        # The skeleton sits at a stable spot in a 1000x700 viewport; the widget is grey until
        # cloudflare draws it, and clicking before that is harmless.
        spots = [(60, 336), (61, 337), (60, 340), (58, 334), (62, 330), (60, 300)]
        clicked = 0

        while time.time() - started < budget:
            if await self.settled():
                return True

            if clicked < len(spots):
                x, y = spots[clicked]
                try:
                    await self.page.wait_for_timeout(1200)
                    await self.page.mouse.move(x, y)
                    await self.page.mouse.down()
                    await self.page.wait_for_timeout(60)
                    await self.page.mouse.up()
                except Exception:
                    pass
                clicked += 1
                continue

            await self.page.wait_for_timeout(800)
        return await self.settled()

    async def ensure(self):
        """Returns only when the site's own document is up and clearance is held.

        Three rounds is enough: a solve can take most of a minute now, and the app gives up
        after five, so a fourth round could only ever time out on the caller's side.
        """
        for round_ in range(3):
            trace("ensure round %d" % round_)
            if await self.cleared() and await self.settled():
                trace("ensure already good")
                return
            trace("ensure nav")
            await self.nav()
            trace("ensure solving")
            if await self.solve():
                trace("ensure solved, settling")
                # The clearance lands before the document swap finishes, so wait for the real
                # host document before letting a caller run an XHR against it.
                await self.settle()
                if await self.settled():
                    trace("ensure settled")
                    return
        await self.settle()
        if not await self.settled():
            title = ""
            try:
                title = (await self.page.title())[:80]
            except Exception:
                pass
            note("cloudflare did not settle; page title " + repr(title))
            raise RuntimeError("Cloudflare's check did not finish: " + title)

    async def settled(self):
        try:
            title = await self.page.title()
            return (self.page.url.startswith(ORIGIN)
                    and "chrome-error" not in self.page.url
                    and "Just a moment" not in title)
        except Exception:
            return False

    async def settle(self, budget=25):
        started = time.time()
        while time.time() - started < budget:
            if await self.settled():
                await self.page.wait_for_timeout(600)
                return True
            await self.page.wait_for_timeout(500)
        return False

    async def track(self, track_id):
        """Reads the track page and pulls the server-rendered itemMusic block.

        24bit renders the lossless CDN url straight into the page, so the file is reachable
        without touching the quota-checked endpoint at all. The reply is a dict so the caller
        can tell "no url here" apart from "24bit served its visit-limit page instead".
        """
        import re
        await self.ensure()
        for attempt in range(2):
            await self.nav(ORIGIN + "/music/a/" + track_id)
            try:
                await self.page.wait_for_timeout(1500)
                await self.page.wait_for_load_state("networkidle", timeout=30000)
                raw = await self.page.content()
            except Exception:
                continue
            html = raw.replace('\\"', '"')
            match = re.search(r'"itemMusic":\{(.*?)\},"user"', html)
            if match:
                return {"block": match.group(1), "limited": False}
            # A spent visit allowance replaces the whole page with a notice; that is not the
            # challenge, so retrying would only burn more of the allowance.
            if "今日访问已达限额" in raw or "今日下载已达限额" in raw:
                return {"block": "", "limited": True}
            # Only the challenge interstitial earns a second read. Any other page that simply
            # carries no audio would look identical on a retry, and every read is a visit.
            try:
                title = await self.page.title()
            except Exception:
                title = ""
            if "Just a moment" not in title and "chrome-error" not in self.page.url:
                return {"block": "", "limited": False}
            await self.ensure()
        return {"block": "", "limited": False}

    async def api(self, path, body):
        """Calls the endpoint from inside the page: same origin, real cookie, real browser."""
        trace("api begin " + path)
        script = """async (payload) => {
            const r = await fetch(payload.path, {
                method: 'POST',
                headers: {'content-type': 'application/json'},
                body: JSON.stringify(payload.body),
                credentials: 'include'
            });
            const text = await r.text();
            return r.status + '\\n' + text;
        }"""
        for attempt in range(2):
            try:
                trace("api evaluate attempt %d" % attempt)
                raw = await self.page.evaluate(script, {"path": path, "body": body})
                trace("api evaluate returned %d chars" % len(raw or ""))
                status, _, text = raw.partition("\n")
                if int(status) < 400 or "html" not in text[:200].lower():
                    return text
            except Exception as error:
                trace("api evaluate failed: " + type(error).__name__ + " " + str(error)[:120])
                if attempt == 1:
                    raise
            # Either a refused fetch or the interstitial again: rebuild the session and retry.
            trace("api re-ensuring")
            await self.ensure()
        return text


async def main():
    driver = Driver()
    loop = asyncio.get_event_loop()

    while True:
        line = await loop.run_in_executor(None, sys.stdin.readline)
        if not line:
            break
        line = line.strip()
        if not line:
            continue
        try:
            message = json.loads(line)
        except ValueError:
            continue

        cmd = message.get("cmd")
        trace("cmd " + str(cmd))
        try:
            # Every command may be the first one: start() launches once and is a no-op after,
            # so a cold call cannot land on a null page.
            if cmd in ("cookie", "api", "search", "mint", "track"):
                await driver.start()
            if cmd == "start":
                await driver.start()
                out({"ok": True, "ua": await driver.page.evaluate("navigator.userAgent"), "cookies": await driver.cookies()})
            elif cmd == "cookie":
                await driver.ensure()
                out({"ok": True, "cookies": await driver.cookies(),
                     "ua": await driver.page.evaluate("navigator.userAgent")})
            elif cmd == "api":
                await driver.ensure()
                out({"ok": True, "text": await driver.api(message["path"], message["body"])})
            elif cmd == "search":
                await driver.ensure()
                out({"ok": True, "text": await driver.api("/api/player/searchOnlineMusicOne",
                                                          {"keyword": message["name"], "page": message.get("page", 1)})})
            elif cmd == "mint":
                await driver.ensure()
                # The quota on findMusicPage is keyed on the ip this body carries, not on the
                # address the request actually comes from. A fixed value therefore burns through
                # its allowance in a few calls and answers {"result": "limit"} forever after;
                # a fresh random one has never been seen by the counter. This is also not a
                # page read, so the per-ip visit cap that closes /music/a/<id> never applies.
                ip = "%d.%d.%d.%d" % (random.randint(11, 223), random.randint(0, 255),
                                      random.randint(0, 255), random.randint(1, 254))
                trace("mint ip " + ip)
                out({"ok": True, "text": await driver.api("/api/music/findMusicPage",
                                                          {"type": "a", "id": message["id"], "ip": ip})})
            elif cmd == "track":
                await driver.start()
                found = await driver.track(message["id"])
                out({"ok": True, "text": found["block"], "limited": found["limited"]})
            elif cmd == "quit":
                out({"ok": True})
                break
            else:
                out({"ok": False, "error": "unknown command " + str(cmd)})
        except Exception as error:
            trace("cmd " + str(cmd) + " failed: " + type(error).__name__ + " " + str(error)[:150])
            detail = type(error).__name__ + ": " + str(error)[:200]
            note("cmd " + str(cmd) + " failed: " + detail[:200])
            out({"ok": False, "error": detail})

    if driver.ctx:
        try:
            await driver.ctx.close()
        except Exception:
            pass
    if driver.play:
        await driver.play.stop()


if __name__ == "__main__":
    # Replies are pure ASCII JSON; a fixed stream encoding stops the app's decoder and this
    # process from disagreeing about the bytes.
    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="strict")
    except Exception:
        pass
    asyncio.run(main())
