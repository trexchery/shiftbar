"""Draws the panel (claude_swap.panel) under the menu bar item: a borderless window, its three parts (the head, the agents or the
accounts, the actions) and a timer while it is open.

A left click on the item opens it, a right click opens the menu as before.
"""
from __future__ import annotations

import subprocess
import time

import AppKit
import objc
from Foundation import NSMakePoint, NSMakeRect, NSObject, NSTimer

from claude_swap import panel

_FONTS: dict = {}
_COLOURS: dict = {}
_ICONS: dict = {}
_WIDTHS: dict = {}


def font(size, bold=False):
    """Figures of one width, so a running clock never moves what stands beside it."""
    key = (round(size, 1), bold)
    if key not in _FONTS:
        _FONTS[key] = AppKit.NSFont.monospacedDigitSystemFontOfSize_weight_(key[0], AppKit.NSFontWeightBold if bold == 2 else AppKit.NSFontWeightSemibold if bold else AppKit.NSFontWeightRegular)
    return _FONTS[key]


def colour(text):
    if text not in _COLOURS:
        r, g, b = (int(text[i:i + 2], 16) / 255 for i in (1, 3, 5))
        _COLOURS[text] = AppKit.NSColor.colorWithSRGBRed_green_blue_alpha_(r, g, b, 1)
    return _COLOURS[text]


def letters(text, size, bold, tint=None):
    attributes = {AppKit.NSFontAttributeName: font(size, bold)}
    if tint:
        attributes[AppKit.NSForegroundColorAttributeName] = colour(tint)
    return AppKit.NSAttributedString.alloc().initWithString_attributes_(text, attributes)


def measure(text, size, bold=False) -> float:
    key = (text, round(size, 1), bold)
    if key not in _WIDTHS:
        if len(_WIDTHS) > 4000:  # clocks write a new text every second
            _WIDTHS.clear()
        _WIDTHS[key] = letters(text, size, bold).size().width
    return _WIDTHS[key]


def icon(name, size, tint):
    key = (name, size, tint)
    if key not in _ICONS:
        image = AppKit.NSImage.imageWithSystemSymbolName_accessibilityDescription_(name, None)
        if image is not None:
            settings = AppKit.NSImageSymbolConfiguration.configurationWithPointSize_weight_(size, AppKit.NSFontWeightRegular)
            image = image.imageWithSymbolConfiguration_(settings.configurationByApplyingConfiguration_(
                AppKit.NSImageSymbolConfiguration.configurationWithPaletteColors_([colour(tint)])))
        _ICONS[key] = image
    return _ICONS[key]


def draw(scene, dirty=None):
    for op in scene.ops:
        if op[0] in ("rect", "bar"):
            _, x, y, w, h, r, fill, line, *parts = op
            if dirty and (y > dirty[1] or y + h < dirty[0]):
                continue
            inset = 0.5 if line else 0
            path = AppKit.NSBezierPath.bezierPathWithRoundedRect_xRadius_yRadius_(NSMakeRect(x + inset, y + inset, w - 2 * inset, h - 2 * inset), r, r)
            if fill:
                colour(fill).setFill()
                path.fill()
            if parts and parts[0]:
                AppKit.NSGraphicsContext.saveGraphicsState()
                path.addClip()
                for px, py, pw, ph, tint, *corner in parts[0]:
                    colour(tint).setFill()
                    if corner:
                        AppKit.NSBezierPath.bezierPathWithRoundedRect_xRadius_yRadius_(NSMakeRect(px, py, pw, ph), corner[0], corner[0]).fill()
                    else:
                        AppKit.NSRectFill(NSMakeRect(px, py, pw, ph))
                AppKit.NSGraphicsContext.restoreGraphicsState()
            if line:
                colour(line).setStroke()
                path.setLineWidth_(1 if fill else 1.5)
                path.stroke()
        elif op[0] in ("dash", "line"):
            _, x, y, a, b, wide, tint = op
            colour(tint).setStroke()
            if op[0] == "dash":
                path = AppKit.NSBezierPath.bezierPathWithRoundedRect_xRadius_yRadius_(NSMakeRect(x + 0.5, y + 0.5, a - 1, b - 1), wide, wide)
                path.setLineDash_count_phase_((3, 3), 2, 0)
            else:
                path = AppKit.NSBezierPath.bezierPath()
                path.moveToPoint_((x, y))
                path.lineToPoint_((a, b))
                path.setLineWidth_(wide)
                path.setLineCapStyle_(AppKit.NSLineCapStyleRound)
            path.stroke()
        elif op[0] == "text":
            _, x, base, text, size, bold, tint = op
            if dirty and (base + size < dirty[0] or base - size > dirty[1]):
                continue
            letters(text, size, bold, tint).drawAtPoint_(NSMakePoint(x, base - font(size, bold).ascender()))
        elif op[0] == "icon":
            _, x, y, size, name, tint = op
            if (image := icon(name, size, tint)) is not None:
                s = image.size()
                place(image, x - s.width / 2, y - s.height / 2, s.width, s.height)


def place(image, x, y, w, h):
    image.drawInRect_fromRect_operation_fraction_respectFlipped_hints_(NSMakeRect(x, y, w, h), AppKit.NSZeroRect, AppKit.NSCompositingOperationSourceOver, 1, True, None)


def same(a, b) -> bool:
    """A window is a new reading each second, and still the same window."""
    return panel.key_of(a) == panel.key_of(b) if isinstance(a, dict) and isinstance(b, dict) else a == b


class SceneView(AppKit.NSView):
    """One scene. `clicked`: told what stands under a click."""

    def initWithClicked_(self, clicked):
        self = objc.super(SceneView, self).initWithFrame_(NSMakeRect(0, 0, 10, 10))
        if self is not None:
            self.clicked, self.scene, self.pressed = clicked, panel.Scene(), (None, None)
        return self

    def isFlipped(self):
        return True

    def acceptsFirstMouse_(self, _event):
        return True

    def drawRect_(self, rect):
        draw(self.scene, (rect.origin.y, rect.origin.y + rect.size.height))

    @objc.python_method
    def under(self, event):
        at = self.convertPoint_fromView_(event.locationInWindow(), None)
        return self.scene.at(at.x, at.y)

    def mouseDown_(self, event):
        self.pressed = self.under(event), tuple(self.window().frame().origin)
        self.window().performWindowDragWithEvent_(event) if self.pressed[0] is None else None

    def mouseUp_(self, event):
        """A click: pressed and let go on the same thing, with the window where it was."""
        (what, origin), self.pressed = self.pressed, (None, None)
        if what and origin == tuple(self.window().frame().origin) and (now := self.under(event)) and now[0] == what[0] and same(now[1], what[1]):
            self.clicked(*what)

    @objc.python_method
    def show(self, scene):
        if scene.ops != self.scene.ops:  # nothing is painted anew for a second in which nothing moved
            self.scene = scene
            self.setNeedsDisplay_(True)
        else:
            self.scene = scene


class Back(AppKit.NSView):
    """The panel's ground and its frame."""

    look = panel.DARK

    def drawRect_(self, _rect):
        size = self.bounds().size
        draw(panel.Scene(ops=[("rect", 0, 0, size.width, size.height, 12, self.look["back"], self.look["frame"])]))


class Thumb(AppKit.NSScroller):
    """A thin mark in the margin beside the cards, never a bar over them."""

    look = panel.DARK

    @classmethod
    def isCompatibleWithOverlayScrollers(cls):
        return True

    def drawKnobSlotInRect_highlight_(self, _rect, _highlight):
        pass

    def drawKnob(self):
        knob, wide = self.rectForPart_(AppKit.NSScrollerKnob), self.bounds().size.width
        draw(panel.Scene(ops=[("rect", wide - 8, knob.origin.y + 3, 4, max(8, knob.size.height - 6), 2, self.look["faint"], None)]))


class Scroll(AppKit.NSScrollView):
    """What it shows takes the whole width, whichever scroll bars the person chose; the mark lies in the margin."""

    def tile(self):
        size = self.bounds().size
        self.contentView().setFrame_(self.bounds())
        if self.verticalScroller() is not None:
            self.verticalScroller().setFrame_(NSMakeRect(size.width - 12, 0, 12, size.height))


class Fade(AppKit.NSView):
    """Over the last points of the list while there is more below: it runs out instead of being cut."""

    look = panel.DARK

    def hitTest_(self, _point):
        return None  # clicks go to what lies under it

    def drawRect_(self, _rect):
        ground = colour(self.look["back"])
        AppKit.NSGradient.alloc().initWithStartingColor_endingColor_(ground, ground.colorWithAlphaComponent_(0)).drawInRect_angle_(self.bounds(), 90)


class PanelWindow(AppKit.NSPanel):
    def canBecomeKeyWindow(self):
        return True

    def cancelOperation_(self, _sender):  # Esc
        self.owner.close()


class Panel(NSObject):
    """`state()` gives what to show; `act(what, about)` does what a click asks."""

    def initWithState_act_(self, state, act):
        self = objc.super(Panel, self).init()
        if self is None:
            return None
        self.state, self.act = state, act
        self.opened, self.pinned = set(), False
        self.told, self.told_until, self.at, self.goal, self.leaves, self.mover = {}, None, None, None, None, None  # the accounts' tiles, and where they are going
        self.timer = self.monitor = self.item = self.menu = None
        self.closed_at = 0.0
        style = AppKit.NSWindowStyleMaskBorderless | AppKit.NSWindowStyleMaskNonactivatingPanel
        window = PanelWindow.alloc().initWithContentRect_styleMask_backing_defer_(NSMakeRect(0, 0, panel.WIDE, panel.HEIGHT), style, AppKit.NSBackingStoreBuffered, True)
        window.owner = self
        window.setOpaque_(False)
        window.setBackgroundColor_(AppKit.NSColor.clearColor())
        window.setHasShadow_(True)
        window.setReleasedWhenClosed_(False)
        window.setLevel_(AppKit.NSFloatingWindowLevel)  # over other windows, under a dialog
        window.setHidesOnDeactivate_(False)
        window.setCollectionBehavior_(AppKit.NSWindowCollectionBehaviorCanJoinAllSpaces | AppKit.NSWindowCollectionBehaviorFullScreenAuxiliary)
        back = Back.alloc().initWithFrame_(NSMakeRect(0, 0, panel.WIDE, panel.HEIGHT))
        back.setWantsLayer_(True)
        back.layer().setCornerRadius_(12)
        back.layer().setMasksToBounds_(True)
        window.setContentView_(back)
        self.head = SceneView.alloc().initWithClicked_(self.clicked)
        self.body = SceneView.alloc().initWithClicked_(self.clicked)
        self.foot = SceneView.alloc().initWithClicked_(self.clicked)
        self.scroll = Scroll.alloc().initWithFrame_(NSMakeRect(0, 0, 10, 10))
        self.scroll.setDrawsBackground_(False)
        self.scroll.setVerticalScroller_(Thumb.alloc().init())
        self.scroll.setHasVerticalScroller_(True)
        self.scroll.setAutohidesScrollers_(True)
        self.scroll.setScrollerStyle_(AppKit.NSScrollerStyleOverlay)
        self.scroll.setDocumentView_(self.body)
        self.fade = Fade.alloc().initWithFrame_(NSMakeRect(0, 0, 10, 24))
        self.scroll.contentView().setPostsBoundsChangedNotifications_(True)
        AppKit.NSNotificationCenter.defaultCenter().addObserver_selector_name_object_(self, "scrolled:", AppKit.NSViewBoundsDidChangeNotification, self.scroll.contentView())
        for view in (self.head, self.scroll, self.fade, self.foot):
            back.addSubview_(view)
        self.window, self.back, self.size = window, back, None
        return self

    # ---- The menu bar item ----

    @objc.python_method
    def attach(self, item):
        """Takes the item's left click; its menu moves to the right click."""
        self.item, self.menu = item, item.menu()
        item.setMenu_(None)
        button = item.button()
        button.setTarget_(self)
        button.setAction_("itemClicked:")
        button.sendActionOn_(AppKit.NSEventMaskLeftMouseUp | AppKit.NSEventMaskRightMouseUp)

    def itemClicked_(self, _sender):
        event = AppKit.NSApp.currentEvent()
        if event is not None and (event.type() == AppKit.NSEventTypeRightMouseUp or event.modifierFlags() & AppKit.NSEventModifierFlagControl):
            self.show_menu()
        elif self.window.isVisible():
            self.close()
        elif time.monotonic() - self.closed_at > 0.3:  # the same click has just closed it
            self.open()

    @objc.python_method
    def show_menu(self):
        if self.item is None:
            return
        self.item.setMenu_(self.menu)
        self.item.button().performClick_(None)
        self.item.setMenu_(None)

    # ---- Open and closed ----

    @objc.python_method
    def open(self):
        self.stop()
        self.size, self.told, self.at, self.goal = None, {}, None, None
        self.refresh()
        self.window.makeKeyAndOrderFront_(None)
        self.timer = NSTimer.scheduledTimerWithTimeInterval_target_selector_userInfo_repeats_(1.0, self, "tick:", None, True)
        AppKit.NSRunLoop.currentRunLoop().addTimer_forMode_(self.timer, AppKit.NSEventTrackingRunLoopMode)
        mask = AppKit.NSEventMaskLeftMouseDown | AppKit.NSEventMaskRightMouseDown
        self.monitor = AppKit.NSEvent.addGlobalMonitorForEventsMatchingMask_handler_(mask, lambda _event: None if self.pinned else self.close())
        self.act("open", True)

    @objc.python_method
    def close(self):
        if not self.window.isVisible():
            return
        self.window.orderOut_(None)
        self.closed_at = time.monotonic()
        self.stop()
        self.act("open", False)

    @objc.python_method
    def stop(self):
        if self.timer is not None:
            self.timer.invalidate()
        self.rest()
        if self.monitor is not None:
            AppKit.NSEvent.removeMonitor_(self.monitor)
        self.timer = self.monitor = None

    def scrolled_(self, _note):
        seen = self.scroll.contentView().bounds()
        self.fade.setHidden_(seen.origin.y + seen.size.height >= self.body.scene.height - 2)

    def tick_(self, _timer):
        self.refresh()

    # ---- What it shows ----

    @objc.python_method
    def refresh(self):
        state, now = self.state(), time.time()
        view = state.get("view")
        dark = self.window.effectiveAppearance().bestMatchFromAppearancesWithNames_([AppKit.NSAppearanceNameAqua, AppKit.NSAppearanceNameDarkAqua]) == AppKit.NSAppearanceNameDarkAqua
        look = panel.DARK if dark else panel.LIGHT
        head, foot = panel.HEAD if view else panel.TITLE, panel.FOOT
        tall = panel.HEIGHT if view else 0  # it keeps its height whatever the agents do
        self.place(state.get("accounts") or [])
        body = panel.body(state, measure, look, now, at=self.at, opened=self.opened)
        height = tall or min(panel.HEIGHT, head + body.height + foot)
        if (height, head) != self.size:
            self.lay_out(height, head, foot)
        if self.back.look is not look:
            self.back.look = self.scroll.verticalScroller().look = self.fade.look = look
            self.back.setNeedsDisplay_(True)
            self.fade.setNeedsDisplay_(True)
        seen = self.scroll.frame().size
        self.body.setFrameSize_(AppKit.NSMakeSize(seen.width, max(body.height, seen.height)))
        self.head.show(panel.header(state, measure, look, now))
        self.body.show(body)
        self.foot.show(panel.footer(state, measure, look, now, pinned=self.pinned))
        self.scrolled_(None)

    @objc.python_method
    def place(self, groups):
        """The accounts' tiles: at rest, or on their way to where a click or a switch has sent them."""
        if self.told and self.window.isVisible() and not AppKit.NSPointInRect(AppKit.NSEvent.mouseLocation(), self.window.frame()):
            self.told_until = self.told_until or time.monotonic() + 6
            if time.monotonic() > self.told_until:  # looked at, and left: the one in use shows again
                self.told = {}
        else:
            self.told_until = None
        for g in groups:  # in use now: it is told anyway
            if any(a["active"] and a["number"] == self.told.get(g["cli"]) for a in g["accounts"]):
                self.told.pop(g["cli"])
        goal = panel.places(groups, measure, self.told)
        if goal != self.goal:
            still = self.at is None or not self.window.isVisible() or AppKit.NSWorkspace.sharedWorkspace().accessibilityDisplayShouldReduceMotion()
            self.goal, self.leaves = goal, None if still else (self.at, time.monotonic())
            if self.leaves and self.mover is None:
                self.mover = NSTimer.scheduledTimerWithTimeInterval_target_selector_userInfo_repeats_(1 / 60, self, "move:", None, True)
        part = min(1, (time.monotonic() - self.leaves[1]) / 0.34) if self.leaves else 1
        self.at = goal if part >= 1 else panel.between(self.leaves[0], goal, part)
        if part >= 1:
            self.rest()

    @objc.python_method
    def rest(self):
        if self.mover is not None:
            self.mover.invalidate()
        self.mover = self.leaves = None

    def move_(self, _timer):
        self.refresh()

    @objc.python_method
    def lay_out(self, height, head, foot):
        self.size, width = (height, head), panel.WIDE
        old = self.window.frame()
        button = self.item.button().window() if self.item is not None else None
        screen = (button.screen() if button is not None else None) or AppKit.NSScreen.mainScreen()
        room = screen.visibleFrame()
        if self.window.isVisible():
            x, top = old.origin.x + old.size.width - width, old.origin.y + old.size.height
        elif button is not None:
            spot = button.frame()
            x, top = spot.origin.x + spot.size.width / 2 - width / 2, spot.origin.y - 6
        else:
            x, top = room.origin.x + room.size.width - width - 12, room.origin.y + room.size.height - 6
        height = min(height, room.size.height - 12)
        x = max(room.origin.x + 8, min(x, room.origin.x + room.size.width - width - 8))
        self.window.setFrame_display_(NSMakeRect(x, max(room.origin.y + 6, top - height), width, height), True)
        self.head.setFrame_(NSMakeRect(0, height - head, width, head))
        self.scroll.setFrame_(NSMakeRect(0, foot, width, height - head - foot))
        self.fade.setFrame_(NSMakeRect(0, foot, width - 12, 24))
        self.foot.setFrame_(NSMakeRect(0, 0, width, foot))

    @objc.python_method
    def clicked(self, what, about):
        if what == "close":
            self.close()
        elif what == "pin":
            self.pinned = not self.pinned
        elif what == "fold":
            self.opened ^= {about}
        elif what == "tile":
            self.told[about[0]] = about[1]
        elif what == "menu":
            self.show_menu()
        else:
            self.act(what, about)
        if self.window.isVisible():
            self.refresh()


# ---- A window's own terminal ----

_TERMINAL = """on run argv
  tell application "Terminal"
    repeat with w in windows
      repeat with t in tabs of w
        if tty of t is item 1 of argv then
          set selected of t to true
          set index of w to 1
          activate
          return "found"
        end if
      end repeat
    end repeat
  end tell
end run"""
_ITERM = """on run argv
  tell application id "com.googlecode.iterm2"
    repeat with w in windows
      repeat with t in tabs of w
        repeat with s in sessions of t
          if tty of s is item 1 of argv then
            select w
            select t
            select s
            activate
            return "found"
          end if
        end repeat
      end repeat
    end repeat
  end tell
end run"""


def show_terminal(tty: str | None, pid: int | None) -> bool:
    """Brings the terminal tab an agent runs in to the front: Terminal and iTerm say which tab has which tty, any other app comes
    forward as a whole. macOS asks once whether Shiftbar may talk to that terminal."""
    if tty:
        path = tty if tty.startswith("/dev/") else "/dev/" + tty
        for bundle, script in (("com.apple.Terminal", _TERMINAL), ("com.googlecode.iterm2", _ITERM)):
            if not AppKit.NSRunningApplication.runningApplicationsWithBundleIdentifier_(bundle):
                continue
            try:
                done = subprocess.run(["/usr/bin/osascript", "-e", script, path], capture_output=True, text=True, timeout=60, check=False)
            except (OSError, subprocess.TimeoutExpired):
                continue
            if done.stdout.strip() == "found":
                return True
    for _ in range(12):  # up through the shell to the app that shows it
        if not pid or pid <= 1:
            return False
        app = AppKit.NSRunningApplication.runningApplicationWithProcessIdentifier_(pid)
        if app is not None and app.activationPolicy() == AppKit.NSApplicationActivationPolicyRegular:
            return bool(app.activateWithOptions_(AppKit.NSApplicationActivateIgnoringOtherApps))
        parent = subprocess.run(["/bin/ps", "-o", "ppid=", "-p", str(pid)], capture_output=True, text=True, check=False).stdout.strip()
        pid = int(parent) if parent.isdigit() else None
    return False
