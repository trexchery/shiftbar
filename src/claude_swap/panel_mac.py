"""Draws the panel (claude_swap.panel) under the menu bar item: a borderless window, its three parts (the head, the agents or the
accounts, the actions) and a timer while it is open.

A left click on the item opens it, a right click opens the menu as before.
"""
from __future__ import annotations

import subprocess
import time
import warnings

import AppKit
import objc
from Foundation import NSMakePoint, NSMakeRect, NSObject, NSProcessInfo, NSTimer

from claude_swap import panel

# The system's animations, by name: their own bindings would be one more package in the app.
objc.loadBundle("QuartzCore", {}, "/System/Library/Frameworks/QuartzCore.framework")
CALayer, CAReplicatorLayer, CAGradientLayer, CATransaction, CABasicAnimation, CAKeyframeAnimation, CAAnimationGroup, CAMediaTimingFunction = (
    objc.lookUpClass(name) for name in ("CALayer", "CAReplicatorLayer", "CAGradientLayer", "CATransaction", "CABasicAnimation", "CAKeyframeAnimation",
                                        "CAAnimationGroup", "CAMediaTimingFunction"))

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
        elif op[0] == "clip":
            _, x, y, w, h, r, inside = op
            AppKit.NSGraphicsContext.saveGraphicsState()
            AppKit.NSBezierPath.bezierPathWithRoundedRect_xRadius_yRadius_(NSMakeRect(x, y, w, h), min(r, h / 2), min(r, h / 2)).addClip()
            draw(panel.Scene(ops=inside))
            AppKit.NSGraphicsContext.restoreGraphicsState()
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


class Sky(AppKit.NSView):
    """Over the list: the light along the foot of a bar whose project is on its way, and the workers that fly to their cores and
    back. Layers with animations of the system's own: the app draws nothing while they move."""

    def initWithFrame_(self, frame):
        self = objc.super(Sky, self).initWithFrame_(frame)
        if self is not None:
            self.streams, self.scanned, self.light = {}, None, None
            self.setWantsLayer_(True)
        return self

    def isFlipped(self):
        return True

    def hitTest_(self, _point):
        return None

    @objc.python_method
    def clear(self):
        for layer in list(self.layer().sublayers() or []):
            layer.removeFromSuperlayer()
        self.streams, self.scanned, self.light = {}, None, None

    @objc.python_method
    def flow(self, trips, tint):
        """The light runs to the right on the way there, to the left on the way back; `tint(cli)`: the colour."""
        want = {k: t for k, t in trips.items() if t.get("trip") in (panel.GOING, panel.RETURNING) and "bar" in t}
        for key in [k for k, (what, _) in self.streams.items() if k not in want or what != (want[k]["trip"], tint(want[k]["cli"]))]:
            self.streams.pop(key)[1].removeFromSuperlayer()
        CATransaction.begin()
        CATransaction.setDisableActions_(True)
        for key, t in want.items():
            x, y, w, h = t["bar"]
            if key not in self.streams:
                self.streams[key] = (t["trip"], tint(t["cli"])), self.stream(w - panel.SLAB, tint(t["cli"]), t["trip"] == panel.RETURNING)
            self.streams[key][1].setFrame_(NSMakeRect(x + panel.SLAB, y + h - 4, w - panel.SLAB, 4))
        CATransaction.commit()

    @objc.python_method
    def stream(self, w, tint, back):
        step, long, first = 96, 32, colour(tint)
        clip = CALayer.layer()
        clip.setMasksToBounds_(True)
        run = CAReplicatorLayer.layer()
        run.setInstanceCount_(int(w // step) + 3)
        run.setValue_forKeyPath_(step, "instanceTransform.translation.x")
        streak = CAGradientLayer.layer()
        ends = [cg(first.colorWithAlphaComponent_(part), listed=True) for part in (0, 0.85)]
        streak.setColors_(ends[::-1] if back else ends)
        streak.setStartPoint_((0, 0.5))
        streak.setEndPoint_((1, 0.5))
        streak.setFrame_(NSMakeRect(-step, 0, long, 4))
        streak.setCornerRadius_(2)
        run.addSublayer_(streak)
        clip.addSublayer_(run)
        move = CABasicAnimation.animationWithKeyPath_("position.x")
        move.setFromValue_(step if back else 0)
        move.setToValue_(0 if back else step)
        move.setDuration_(0.9)
        move.setRepeatCount_(float("inf"))
        if not still():
            run.addAnimation_forKey_(move, "run")
        self.layer().addSublayer_(clip)
        return clip

    @objc.python_method
    def scan(self, where, tint):
        """A light over the cores of a computer that is being looked for, from end to end every 1.5 seconds."""
        if where == self.scanned:
            return
        if self.light is not None:
            self.light.removeFromSuperlayer()
        self.scanned, self.light = where, None
        if where is None or still():
            return
        x, y, w, h, n = where
        clip, part = CALayer.layer(), (w + 3) / n
        clip.setFrame_(NSMakeRect(x, y, w, h))
        cells = CALayer.layer()
        for i in range(n):
            cell = CALayer.layer()
            cell.setFrame_(NSMakeRect(i * part, 0, part - 3, h))
            cell.setCornerRadius_(3.5)
            cell.setBackgroundColor_(cg(AppKit.NSColor.whiteColor()))
            cells.addSublayer_(cell)
        clip.setMask_(cells)
        band, wide = CAGradientLayer.layer(), part * 5
        band.setColors_([cg(colour(tint).colorWithAlphaComponent_(a), listed=True) for a in (0, 0.5, 0)])
        band.setStartPoint_((0, 0.5))
        band.setEndPoint_((1, 0.5))
        band.setFrame_(NSMakeRect(-wide, 0, wide, h))
        clip.addSublayer_(band)
        move = CABasicAnimation.animationWithKeyPath_("position.x")
        move.setFromValue_(-wide / 2)
        move.setToValue_(w + wide / 2)
        move.setDuration_(1.5)
        move.setRepeatCount_(float("inf"))
        band.addAnimation_forKey_(move, "scan")
        self.layer().addSublayer_(clip)
        self.light = clip

    @objc.python_method
    def fly(self, bar, cores, tint, back):
        """One small square for each worker: up the gap between the bars' times and names, round the corner and along to its core,
        whose shape it takes there."""
        x, y, _w, h = bar
        start, now = (x + panel.SLAB + 7, y + h / 2), NSProcessInfo.processInfo().systemUptime()
        for i, (cx, cy, cw, ch) in enumerate(cores):
            end = (cx + cw / 2, cy + ch / 2)
            up, along = abs(end[1] - start[1]), abs(end[0] - start[0])
            turn = up / max(1, up + along)  # where the bars end and the cores begin
            layer = CALayer.layer()
            layer.setBackgroundColor_(cg(colour(tint)))
            layer.setCornerRadius_(3)
            layer.setOpacity_(0)
            position = CAKeyframeAnimation.animationWithKeyPath_("position")
            position.setValues_([AppKit.NSValue.valueWithPoint_(p) for p in panel.way(start, end)])
            position.setCalculationMode_("paced")
            size = CAKeyframeAnimation.animationWithKeyPath_("bounds.size")
            size.setValues_([AppKit.NSValue.valueWithSize_(s) for s in ((9, 9), (9, 9), (cw, ch))])
            size.setKeyTimes_([0, max(turn, 0.75), 1])
            seen = CAKeyframeAnimation.animationWithKeyPath_("opacity")
            seen.setValues_([0, 1, 1])
            seen.setKeyTimes_([0, 0.12, 1])
            flight = CAAnimationGroup.animation()
            flight.setAnimations_([position, size, seen])
            flight.setDuration_(FLIGHT)
            flight.setBeginTime_(now + i * APART)
            flight.setTimingFunction_(CAMediaTimingFunction.functionWithControlPoints____(0.45, 0.05, 0.25, 1))
            if back:
                flight.setSpeed_(-1)
            self.layer().addSublayer_(layer)
            layer.addAnimation_forKey_(flight, "flight")
            AppKit.NSTimer.scheduledTimerWithTimeInterval_repeats_block_(i * APART + FLIGHT + 0.05, False, lambda _t, gone=layer: gone.removeFromSuperlayer())


FLIGHT, APART = 0.52, 0.06


def cg(tint, listed=False):
    """The layers' kind of colour. Without the bindings of Quartz it comes as a bare pointer, which is no fault here; `listed`: to go
    into a list, where it has to be an object."""
    with warnings.catch_warnings():
        warnings.simplefilter("ignore", objc.ObjCPointerWarning)
        found = tint.CGColor()
    return objc.objc_object(c_void_p=found.pointerAsInteger) if listed and isinstance(found, objc.ObjCPointer) else found


def still() -> bool:
    return bool(AppKit.NSWorkspace.sharedWorkspace().accessibilityDisplayShouldReduceMotion())


class Back(AppKit.NSView):
    """The panel's ground and its frame."""

    look = panel.DARK

    def drawRect_(self, _rect):
        size = self.bounds().size
        draw(panel.Scene(ops=[("rect", 0, 0, size.width, size.height, 12, self.look["back"], self.look["frame"])]))


class Scroll(AppKit.NSScrollView):
    """The list. It moves together with what lies over it, and comes to rest on a whole piece."""

    @classmethod
    def isCompatibleWithResponsiveScrolling(cls):
        return False

    def scrollWheel_(self, event):
        self.owner.turned(event.phase())
        objc.super(Scroll, self).scrollWheel_(event)


class Ends(SceneView):
    """Over the list: the heading that is held, the edges of what lies below and how many those are. The rest of it is not there."""

    def hitTest_(self, point):
        at = self.convertPoint_fromView_(point, self.superview())
        return self if AppKit.NSPointInRect(at, self.bounds()) and self.owner.deck.over(at.y) else None

    def mouseDown_(self, event):
        self.owner.pressed(self.convertPoint_fromView_(event.locationInWindow(), None).y)

    def mouseUp_(self, _event):
        pass

    def scrollWheel_(self, event):
        self.owner.scroll.scrollWheel_(event)


class PanelWindow(AppKit.NSPanel):
    def canBecomeKeyWindow(self):
        return True

    def cancelOperation_(self, _sender):  # Esc
        if self.owner.state().get("connecting"):
            self.owner.clicked("connect", {"stop": True})
        else:
            self.owner.close()


class Panel(NSObject):
    """`state()` gives what to show; `act(what, about)` does what a click asks."""

    def initWithState_act_(self, state, act):
        self = objc.super(Panel, self).init()
        if self is None:
            return None
        self.state, self.act = state, act
        self.opened, self.pinned, self.held = set(), False, False  # `held`: a computer is being connected, and the person at the other one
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
        self.sky = Sky.alloc().initWithFrame_(NSMakeRect(0, 0, 10, 10))
        self.body.addSubview_(self.sky)
        self.trips, self.landed, self.stood, self.last_parts, self.glide = None, {}, {}, [], None  # work on other computers, and where every part was
        self.foot = SceneView.alloc().initWithClicked_(self.clicked)
        self.scroll = Scroll.alloc().initWithFrame_(NSMakeRect(0, 0, 10, 10))
        self.scroll.setDrawsBackground_(False)
        self.scroll.setDocumentView_(self.body)
        self.ends = Ends.alloc().initWithClicked_(self.clicked)
        self.scroll.owner = self.ends.owner = self
        self.deck, self.listed, self.held_by, self.going = panel.Deck(), None, False, None  # `going`: where the list is on its way to
        self.scroll.contentView().setPostsBoundsChangedNotifications_(True)
        AppKit.NSNotificationCenter.defaultCenter().addObserver_selector_name_object_(self, "scrolled:", AppKit.NSViewBoundsDidChangeNotification, self.scroll.contentView())
        for view in (self.head, self.scroll, self.ends, self.foot):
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
        self.trips, self.landed, self.stood, self.glide = None, {}, {}, None
        self.sky.clear()
        self.deck, self.listed, self.held_by, self.going = panel.Deck(), None, False, None
        self.scroll_to(0)
        self.refresh()
        self.window.makeKeyAndOrderFront_(None)
        self.timer = NSTimer.scheduledTimerWithTimeInterval_target_selector_userInfo_repeats_(1.0, self, "tick:", None, True)
        AppKit.NSRunLoop.currentRunLoop().addTimer_forMode_(self.timer, AppKit.NSEventTrackingRunLoopMode)
        mask = AppKit.NSEventMaskLeftMouseDown | AppKit.NSEventMaskRightMouseDown
        self.monitor = AppKit.NSEvent.addGlobalMonitorForEventsMatchingMask_handler_(mask, lambda _event: None if self.pinned or self.held else self.close())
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

    # ---- The list and its end ----

    def scrolled_(self, _note):
        if self.listed is not None:
            self.show_list()

    @objc.python_method
    def scroll_to(self, y):
        self.scroll.contentView().scrollToPoint_((0, y))
        self.scroll.reflectScrolledClipView_(self.scroll.contentView())

    @objc.python_method
    def turned(self, phase):
        """The wheel, or fingers on a touchpad: once they are gone and the list is still, it settles on a whole piece."""
        self.going = None
        if phase & (AppKit.NSEventPhaseEnded | AppKit.NSEventPhaseCancelled):
            self.held_by = False
        elif phase & (AppKit.NSEventPhaseBegan | AppKit.NSEventPhaseChanged | AppKit.NSEventPhaseStationary):
            self.held_by = True
        NSObject.cancelPreviousPerformRequestsWithTarget_selector_object_(self, "settle:", None)
        self.performSelector_withObject_afterDelay_("settle:", None, 0.13)

    def settle_(self, _):
        if self.listed is None or self.held_by or not self.window.isVisible():
            return
        at = self.scroll.contentView().bounds().origin.y
        self.glide_to(self.deck.settle(at, self.deck.end(self.listed.height, self.deck.view)), 0.16)

    @objc.python_method
    def glide_to(self, y, takes=0.22):
        at = self.scroll.contentView().bounds().origin.y
        if abs(y - at) < 0.6:
            return
        if still():
            self.scroll_to(y)
        else:
            self.going = (at, y, time.monotonic(), takes)
            self.go()

    @objc.python_method
    def pressed(self, y):
        if (to := self.deck.press(y)) is not None:
            self.glide_to(min(to, self.deck.end(self.listed.height, self.deck.view)))

    @objc.python_method
    def show_list(self):
        """The list as it lies now, and over it what has no room."""
        now, seen = time.monotonic(), self.scroll.contentView().bounds()
        self.deck.place(self.listed, seen.origin.y, seen.size.height, now, still() or not self.window.isVisible())
        body, over = self.deck.split(self.listed, now, panel.LIST)
        look = self.back.look
        says, late = self.deck.says(self.listed)
        if says:
            beyond = panel.room(len(self.deck.items) - 1 - self.deck.last)
            x, base = panel.EDGE + panel.SLAB + 14, panel.middle(seen.size.height - beyond / 2, 12)
            over.ops[:0] = [("text", x, base, says, 12, False, look["soft"]), ("text", x + measure(says, 12, False), base, late, 12, True, look["warn"])]
        self.body.show(body)
        self.ends.show(over)
        self.sky.flow(body.trips, lambda cli: look.get(cli, look["soft"]))
        self.sky.scan(body.scan, look["text"])
        if self.deck.moving(now):
            self.go()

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
        moment = time.monotonic()
        # Work that begins on another computer: its cores wait for the workers that now set out, then all of them are lit for a while.
        if self.trips is not None and self.window.isVisible() and not still():
            there = {k for k, trip in panel.trips(view, now).items() if trip == panel.THERE} if view else set()
            self.landed = {k: t for k, t in self.landed.items() if k in there}
            for key in there:
                if self.trips.get(key, {}).get("trip") != panel.THERE:
                    self.landed[key] = moment + FLIGHT
        coming = {k for k, t in self.landed.items() if moment < t + 4}
        body = panel.body(state, measure, look, now, at=self.at, opened=self.opened, fresh=coming, due={k for k in coming if moment < self.landed[k]})
        height = tall or min(panel.HEIGHT, head + body.height + foot)
        if (height, head) != self.size:
            self.lay_out(height, head, foot)
        if self.back.look is not look:
            self.back.look = look
            self.back.setNeedsDisplay_(True)
        seen = self.scroll.frame().size
        at = self.scroll.contentView().bounds().origin.y
        self.deck.place(body, at, seen.height, moment, still() or not self.window.isVisible())
        end = self.deck.end(body.height, seen.height)
        gone = at > end + 0.6 and self.window.isVisible() and not still()  # it has become shorter: it glides to its end, and is as long as that takes
        self.body.setFrameSize_(AppKit.NSMakeSize(seen.width, seen.height + (at if gone else end)))
        if gone and self.going is None and not self.held_by:
            self.glide_to(end)
        self.head.show(panel.header(state, measure, look, now))
        self.travel(self.deck.seen(body), look)
        self.sky.setFrame_(self.body.bounds())
        self.listed = panel.moved(body, *self.on_the_way())
        self.show_list()
        if self.lighting(state):
            self.go()
        self.foot.show(panel.footer(state, measure, look, now, pinned=self.pinned))

    @objc.python_method
    def travel(self, scene, look):
        """What has changed about the work on other computers since the last picture, shown as a journey; and every part that
        stands elsewhere now glides there."""
        before, self.trips = self.trips, scene.trips
        stands = {key: y for key, _, y, _, _ in scene.parts}
        if before is None or not self.window.isVisible() or still():
            self.stood, self.glide = stands, None
        else:
            if stands != self.stood:
                was, part = self.on_the_way()
                old = {key: self.stood[key] + (was[key] - self.stood[key]) * (1 - part) ** 3 if key in was else self.stood[key] for key in self.stood}
                for key, win, *_ in self.last_parts:
                    if win and key in old:
                        old.setdefault(win, old[key])
                self.stood, self.glide = stands, (old, time.monotonic())
                self.go()
            tint = lambda cli: look.get(cli, look["soft"])
            for key, t in scene.trips.items():
                was = before.get(key, {})
                if t.get("trip") == panel.THERE != was.get("trip") and t.get("cores") and "bar" in t:
                    self.sky.fly(t["bar"], t["cores"], tint(t["cli"]), False)
                    self.go()
            for key, was in before.items():
                if was.get("trip") == panel.THERE != scene.trips.get(key, {}).get("trip") and was.get("cores") and "bar" in was:
                    self.sky.fly(scene.trips.get(key, was).get("bar", was["bar"]), was["cores"], tint(was["cli"]), True)
        self.last_parts = scene.parts

    @objc.python_method
    def lighting(self, state):
        """A computer has just been connected: its cores light up one after the other."""
        step = state.get("connecting")
        return step is not None and step.cores == "lit" and time.time() - step.at < 1

    @objc.python_method
    def on_the_way(self):
        if self.glide is None:
            return {}, 1
        part = min(1, (time.monotonic() - self.glide[1]) / 0.36)
        if part >= 1:
            self.glide = None
            return {}, 1
        return self.glide[0], part

    @objc.python_method
    def go(self):
        if self.mover is None:
            self.mover = NSTimer.scheduledTimerWithTimeInterval_target_selector_userInfo_repeats_(1 / 60, self, "move:", None, True)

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
            if self.leaves:
                self.go()
        part = min(1, (time.monotonic() - self.leaves[1]) / 0.34) if self.leaves else 1
        self.at = goal if part >= 1 else panel.between(self.leaves[0], goal, part)
        if part >= 1:
            self.leaves = None
            if self.glide is None and self.going is None and not self.deck.moving(time.monotonic()) and not self.lighting(self.state()) and not any(time.monotonic() < t + 0.05 for t in self.landed.values()):
                self.rest()

    @objc.python_method
    def rest(self):
        if self.mover is not None:
            self.mover.invalidate()
        self.mover = self.leaves = None

    def move_(self, _timer):
        if self.going is not None:
            start, end, since, takes = self.going
            part = min(1, (time.monotonic() - since) / takes)
            self.scroll_to(start + (end - start) * (1 - (1 - part) ** 3))
            if part >= 1:
                self.going = None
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
        self.ends.setFrame_(NSMakeRect(0, foot, width, height - head - foot))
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
