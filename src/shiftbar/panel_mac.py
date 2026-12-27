"""Draws the panel (shiftbar.panel) under the menu bar item: a borderless window, its three parts (the head, the agents or the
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

from shiftbar import panel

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
        elif op[0] == "fade":  # from the ground above to nothing
            _, x, y, w, h, tint, strong = op
            AppKit.NSGradient.alloc().initWithStartingColor_endingColor_(*(colour(tint).colorWithAlphaComponent_(a) for a in (strong, 0))).drawInRect_angle_(NSMakeRect(x, y, w, h), 90)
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
            self.clicked, self.scene, self.pressed, self.hand = clicked, panel.Scene(), (None, None), None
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
        if self.hand is not None:
            self.hand.grab(self.pressed[0], event)

    def mouseDragged_(self, event):
        if self.hand is not None:
            self.hand.drag(event)

    def rightMouseDown_(self, event):
        """On an account: what can be done with it."""
        what, about = self.under(event) or (None, None)
        if what in ("tile", "account", "unfold"):
            self.clicked("unfold", about)

    def mouseUp_(self, event):
        """A click: pressed and let go on the same thing, with the window where it was; unless something was dragged."""
        if self.hand is not None and self.hand.drop():
            self.pressed = (None, None)
            return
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
            self.streams = {}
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
        self.streams = {}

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
        y = self.convertPoint_fromView_(event.locationInWindow(), None).y
        self.tapped = y if (head := self.owner.deck.head(y)) else None
        if head:  # it can be dragged as well: only a click, once it is over, goes to its beginning
            self.owner.grab(("machine", head[1:]) if head[0] == "m" else None, event)
        else:
            self.owner.pressed(y)

    def mouseDragged_(self, event):
        self.owner.drag(event)

    def mouseUp_(self, _event):
        if not self.owner.drop() and self.tapped is not None:
            self.owner.pressed(self.tapped)
        self.tapped = None

    def scrollWheel_(self, event):
        self.owner.scroll.scrollWheel_(event)


class PanelWindow(AppKit.NSPanel):
    def canBecomeKeyWindow(self):
        return True

    def cancelOperation_(self, _sender):  # Esc
        self.owner.escape()

    def performKeyEquivalent_(self, event):
        """Cut, copy and paste where something is typed: an app of the menu bar has no Edit menu that would do it."""
        does = {"x": "cut:", "c": "copy:", "v": "paste:", "a": "selectAll:", "z": "undo:"}.get(event.charactersIgnoringModifiers())
        if does and event.modifierFlags() & AppKit.NSEventModifierFlagCommand and self.firstResponder().tryToPerform_with_(does, None):
            return True
        return objc.super(PanelWindow, self).performKeyEquivalent_(event)


class Panel(NSObject):
    """`state()` gives what to show; `act(what, about)` does what a click asks."""

    def initWithState_act_(self, state, act):
        self = objc.super(Panel, self).init()
        if self is None:
            return None
        self.state, self.act = state, act
        self.opened, self.pinned, self.held = set(), False, False  # `held`: the setup looks for computers, and the person may be at the other one
        self.told, self.told_until, self.at, self.goal, self.leaves, self.mover = {}, None, None, None, None, None  # the accounts' tiles, and where they are going
        self.shown, self.ease, self.typed, self.ended, self.picking = panel.Shown(), panel.Ease(), None, set(), False  # `typed`: (where, its text field); `picking`: a folder, in the system's window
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
        self.out, self.homing = {}, {}  # its lines; and those that stay until their workers are back, with the moment that is
        self.foot = SceneView.alloc().initWithClicked_(self.clicked)
        self.rows, self.above = SceneView.alloc().initWithClicked_(self.clicked), None  # the accounts, while the settings scroll under them; how they are laid out
        self.scroll = Scroll.alloc().initWithFrame_(NSMakeRect(0, 0, 10, 10))
        self.scroll.setDrawsBackground_(False)
        self.scroll.setDocumentView_(self.body)
        self.ends = Ends.alloc().initWithClicked_(self.clicked)
        self.scroll.owner = self.ends.owner = self.body.hand = self.rows.hand = self
        self.ends.tapped = None
        # What the pointer went down on; what is in the hand; its way to its place once let go, (hold, from, since); and the order
        # that was just dragged, until the backend has it too.
        self.grabbed = self.hold = self.landing = self.order = None
        self.pointer = self.started = self.crept = 0.0  # where it is and was taken, from the top of the view; when the list last moved for it
        self.deck, self.listed, self.held_by, self.going = panel.Deck(), None, False, None  # `going`: where the list is on its way to
        self.scroll.contentView().setPostsBoundsChangedNotifications_(True)
        AppKit.NSNotificationCenter.defaultCenter().addObserver_selector_name_object_(self, "scrolled:", AppKit.NSViewBoundsDidChangeNotification, self.scroll.contentView())
        for view in (self.head, self.scroll, self.ends, self.rows, self.foot):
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
        self.grabbed = self.hold = self.landing = None
        trouble = {about: (why, at) for about, (why, at) in self.shown.trouble.items() if time.monotonic() - at < 600}  # not old, it is still to be read
        self.shown, self.ease, self.ended = panel.Shown(max(0.6, AppKit.NSEvent.doubleClickInterval() + 0.1)), panel.Ease(), set()
        self.shown.trouble = trouble
        self.size, self.told, self.at, self.goal = None, {}, None, None
        self.trips, self.landed, self.stood, self.glide = None, {}, {}, None
        self.out, self.homing = {}, {}
        self.sky.clear()
        self.deck, self.listed, self.held_by, self.going = panel.Deck(), None, False, None
        self.scroll_to(0)
        self.refresh()
        self.window.makeKeyAndOrderFront_(None)
        self.timer = NSTimer.scheduledTimerWithTimeInterval_target_selector_userInfo_repeats_(1.0, self, "tick:", None, True)
        AppKit.NSRunLoop.currentRunLoop().addTimer_forMode_(self.timer, AppKit.NSEventTrackingRunLoopMode)
        mask = AppKit.NSEventMaskLeftMouseDown | AppKit.NSEventMaskRightMouseDown
        self.monitor = AppKit.NSEvent.addGlobalMonitorForEventsMatchingMask_handler_(mask, lambda _event: None if self.pinned or self.held or self.picking else self.close())
        self.act("open", True)

    @objc.python_method
    def settings(self):
        """Opens with the settings showing."""
        if not self.window.isVisible():
            self.open()
        if not self.shown.settings:
            self.clicked("settings", None)

    @objc.python_method
    def escape(self):
        """What is typed or asked is given up first, then the settings, then the panel closes."""
        settings = self.shown.settings
        if self.shown.leave():
            if settings != self.shown.settings:
                self.swapped()
            self.refresh()
        elif self.held:
            self.clicked("setup", "leave")
        else:
            self.close()

    @objc.python_method
    def refused(self, about, why) -> bool:
        """It did not work: that stands where it was asked for. False: that is not on screen now."""
        self.shown.trouble[about] = why, time.monotonic()
        if self.shown.tile == "remove" and about == ("account", *self.shown.account):
            self.shown.tile = None
        if not self.window.isVisible():
            return False
        self.refresh()
        return self.shown.shows(about)

    @objc.python_method
    def close(self):
        if not self.window.isVisible():
            return
        self.drop()
        self.type_nothing()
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

    @objc.python_method
    def swapped(self):
        """The settings have come in place of the computers, or gone: what stands there now unfolds, from the top of the list."""
        self.trips, self.landed, self.homing, self.out = None, {}, {}, {}
        self.going = None
        self.scroll_to(0)
        if not still():
            self.ease.ways["under"] = (0.0, 0.0, 0.0, 0.2)

    # ---- Dragged to another place ----

    @objc.python_method
    def where(self, event):
        """The pointer's place in the list, or among the accounts over it."""
        at = (self.rows if self.over_it() else self.body).convertPoint_fromView_(event.locationInWindow(), None)
        return at.x, at.y

    @objc.python_method
    def over_it(self) -> bool:
        """Whether what is taken, held or just let go is an account that stands over the settings."""
        hold = self.hold or self.landing and self.landing[0]
        what = self.grabbed[0][0] if self.grabbed else hold.kind if hold else None
        return self.above is not None and what in ("tile", "account", "unfold", "row")

    @objc.python_method
    def grab(self, what, event):
        self.grabbed = (what, (0, 0)) if what else None
        self.grabbed = (what, self.where(event)) if what else None
        self.pointer = self.where(event)[1] - self.top()
        self.started = self.pointer

    @objc.python_method
    def top(self):
        return 0 if self.over_it() else self.scroll.contentView().bounds().origin.y

    @objc.python_method
    def creep(self):
        """Near an end of the list, and on its way there, what is in the hand takes the list along: the nearer the faster."""
        now, view, near = time.monotonic(), self.deck.view, 30
        past, self.crept = min(0.05, now - self.crept), now
        deep = self.pointer - near if self.pointer < min(near, self.started - 4) else self.pointer - view + near if self.pointer > max(view - near, self.started + 4) else 0
        if deep and self.listed is not None:
            self.scroll_to(max(0, min(self.deck.end(self.listed.height, view), self.top() + max(-1, min(1, deep / near)) * 900 * past)))
            self.hold.to(self.pointer + self.top() - self.hold.start[1])

    @objc.python_method
    def drag(self, event):
        at = self.where(event)
        if self.hold is None:
            if self.grabbed is None or self.listed is None or max(abs(a - b) for a, b in zip(at, self.grabbed[1])) < 4:
                return
            scene = self.above if self.over_it() else self.listed
            (what, start), self.grabbed = self.grabbed, None
            self.landing = None
            self.hold = panel.take(self.arranged(), scene, *what, start, at, self.at or {})
            if self.hold is None:
                return
            self.going, self.crept = None, time.monotonic()
            self.go()
        self.pointer = at[1] - self.top()
        self.hold.to(at[0] - self.hold.start[0] if self.hold.kind in ("tile", "order") else at[1] - self.hold.start[1])
        self.refresh()

    @objc.python_method
    def drop(self) -> bool:
        """Let go: it settles where the gap is. False: nothing was in the hand."""
        self.grabbed = None
        if self.hold is None:
            return False
        if self.hold.kind == "order":
            now, moved, self.hold = ", ".join(self.hold.now), self.hold.moved, None
            self.clicked("set", ("providerOrder", now)) if moved else self.refresh()
            return True
        hold, before = self.hold, self.state().get("order") or {} if self.order is None else self.order
        order, x, y = panel.in_hand(before, hold), self.held_x(), self.held_y()
        self.hold = None
        if hold.moved:
            self.order = order
            self.act("arranged", order)
        if hold.kind == "tile":
            key = hold.cli, hold.key
            if key in (self.at or {}):
                self.at = {**self.at, key: (x, *self.at[key][1:])}
                self.leaves = None if still() else (self.at, time.monotonic())
        elif not still():
            self.landing = hold, y, time.monotonic()
        self.go()
        self.refresh()
        if hold.kind != "tile" and self.listed is not None:
            if (to := self.deck.reach(("a" if hold.kind == "row" else "m") + hold.key)) is not None:
                self.glide_to(min(to, self.deck.end(self.listed.height, self.deck.view)))
            else:
                self.settle_(None)
        return True

    @objc.python_method
    def held_y(self):
        """Where the row or heading in the hand is, in the list: never out of sight."""
        tall = panel.TILE_TALL if self.hold.kind == "row" else 58
        return max(self.top(), min(self.hold.top + self.hold.by, self.top() + (self.above.height if self.over_it() else self.deck.view) - tall))

    @objc.python_method
    def held_x(self):
        """Where the tile in the hand is: within its row, right of the account in use."""
        hold = self.hold
        if hold.kind != "tile" or (hold.cli, hold.key) not in (self.goal or {}):
            return 0
        wide = self.goal[hold.cli, hold.key][1]
        first = min(x for (cli, n), (x, *_) in self.goal.items() if cli == hold.cli and n in hold.keys)
        return max(first, min(hold.top + hold.by, panel.LIST - wide))

    @objc.python_method
    def arranged(self):
        """What to show, in the order it was dragged into."""
        state = self.state()
        saved = state.get("order") or {}
        if self.order is not None and all(saved.get(k) == v for k, v in self.order.items() if v):
            self.order = None  # the backend has it now
        order = panel.in_hand(saved if self.order is None else self.order, self.hold)
        view = state.get("view")
        self.shown.strip = None if not self.shown.settings else bool(view) if self.shown.strip is None else self.shown.strip
        return {**state, "accounts": panel.accounts_in(state.get("accounts") or [], order), "view": view and {**view, "order": order.get("machines")},
                "strip": bool(view) if self.shown.strip is None else self.shown.strip}

    @objc.python_method
    def hovering(self):
        """What is in the hand or just out of it, drawn over the others."""
        scene, hold = self.above if self.over_it() else self.whole, self.hold or self.landing and self.landing[0]
        if not hold or hold.kind in ("tile", "order"):
            return []
        if self.hold is not None:
            y = self.held_y()
        else:
            _, start, since = self.landing
            goal = next((y for key, _, y, *_ in scene.parts if key == ("a" if hold.kind == "row" else "m") + hold.key), start)
            part = min(1, (time.monotonic() - since) / 0.2)
            y = start + (goal - start) * (1 - (1 - part) ** 3)
        return panel.ghost(scene, hold, y - self.top(), self.back.look)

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
        if self.shown.settings and self.deck.at > 0:  # they go on above
            over.ops.append(("fade", 0, 0, panel.WIDE, 8, look["back"], min(1, self.deck.at / 24)))
        over.ops += [] if self.over_it() else self.hovering()
        self.body.show(body)
        self.ends.show(over)
        self.sky.flow(body.trips, lambda cli: look.get(cli, look["soft"]))
        if self.deck.moving(now):
            self.go()

    def tick_(self, _timer):
        self.refresh()

    # ---- What it shows ----

    @objc.python_method
    def refresh(self):
        state, now = self.arranged(), time.time()
        view = state.get("view")
        dark = self.window.effectiveAppearance().bestMatchFromAppearancesWithNames_([AppKit.NSAppearanceNameAqua, AppKit.NSAppearanceNameDarkAqua]) == AppKit.NSAppearanceNameDarkAqua
        look = panel.DARK if dark else panel.LIGHT
        head, foot = panel.HEAD if state["strip"] else panel.TITLE, panel.FOOT
        tall = panel.HEIGHT if state["strip"] or self.shown.settings else 0  # it keeps its height whatever the agents do
        moment = self.ease.now = time.monotonic()
        self.ease.still = still() or not self.window.isVisible()
        self.place(state.get("accounts") or [])
        # Work that begins on another computer: its cores wait for the workers that now set out, then all of them are lit for a while.
        if self.trips is not None and self.window.isVisible() and not still():
            there = {k for k, trip in panel.trips(view, now).items() if trip == panel.THERE} if view else set()
            self.landed = {k: t for k, t in self.landed.items() if k in there}
            for key in there:
                if self.trips.get(key, {}).get("trip") not in panel.OUT:
                    self.landed[key] = moment + FLIGHT
        if view:
            view = self.until_home(view, now, moment)
            state = {**state, "view": view}
        coming = {k for k, t in self.landed.items() if moment < t + 4}
        body = panel.body(state, measure, look, now, at=self.at, opened=self.opened, fresh=coming, due={k for k in coming if moment < self.landed[k]},
                          held=(self.hold.cli, self.hold.key) if self.hold and self.hold.kind == "tile" else None, shown=self.shown, ease=self.ease, hold=self.hold)
        if self.ease.moving():
            self.go()
        height = tall or min(panel.HEIGHT, head + body.height + foot)
        # The accounts stay where they are and the settings scroll under them, while there is room for a few of those.
        above, listed = panel.parted(body) if body.below else (None, body)
        if above and above.height > height - head - foot - 200:
            above, listed = None, body
        if self.shown.settings and (above is None) != (self.above is None):
            self.scroll_to(0)
        self.above, body = above, listed
        if (height, head, above and above.height) != self.size:
            self.lay_out(height, head, foot, above.height if above else 0)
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
        self.travel(above or self.deck.seen(body), look)
        self.sky.setFrame_(self.body.bounds())
        if self.landing and moment - self.landing[2] >= 0.2:
            self.landing = None
        self.whole = body
        drawn = panel.lifted(panel.moved(above or body, *self.on_the_way()), self.hold or self.landing and self.landing[0], look)
        self.listed = body if above else drawn
        self.rows.show(panel.replace(drawn, ops=drawn.ops + (self.hovering() if self.over_it() else [])) if above else panel.Scene())
        self.show_list()
        self.foot.show(panel.footer(state, measure, look, now, pinned=self.pinned, settings=self.shown.settings))
        self.type_here(above.field if above and above.field else body.field, look, self.rows if above and above.field else self.body)
        fresh = [k for k in body.ends if k != "under" and k not in self.ended and moment - self.ease.ways[k][2] < 1]
        self.ended = set(body.ends)
        if fresh and (to := self.deck.shows(body.ends[fresh[-1]], end)) is not None:  # all that has unfolded is to be seen
            self.glide_to(to)
        elif above and not (self.ease.moving() or self.going or self.held_by or self.hold):  # an account has unfolded over them: they rest on a whole one again
            self.glide_to(self.deck.settle(self.scroll.contentView().bounds().origin.y, end), 0.16)

    @objc.python_method
    def type_nothing(self):
        if self.typed is not None:
            self.typed[1].removeFromSuperview()
            self.typed = None
            self.window.makeFirstResponder_(None)

    @objc.python_method
    def type_here(self, field, look, home):
        """A text field of the system's own, over its place in the view."""
        if field is None or self.typed and self.typed[0] != field[0]:
            self.type_nothing()
        if field is None:
            return
        key, x, y, w, h, size, text, hint = field
        spot = next((how for (k, *_), (how, _) in zip(self.deck.items, self.deck.spots) if k == key), None) if home is self.body else "open"
        if self.typed is None:
            if self.ease.moving():
                return
            box = AppKit.NSTextField.alloc().initWithFrame_(NSMakeRect(x, y, w, h))
            box.setBordered_(False)
            box.setDrawsBackground_(False)
            box.setFocusRingType_(AppKit.NSFocusRingTypeNone)
            box.setFont_(font(size, size > 13))
            box.setTextColor_(colour(look["text"]))
            box.setPlaceholderAttributedString_(letters(hint, size, False, look["faint"]))
            box.setStringValue_(text)
            box.cell().setScrollable_(True)
            box.cell().setUsesSingleLineMode_(True)
            box.setDelegate_(self)
            self.typed = key, box
            home.addSubview_(box)
            self.window.makeFirstResponder_(box)
            if key == "c+ssh":  # what it lists is to be seen too
                to = self.deck.shows(self.whole.ends.get("more computers", key), self.deck.end(self.whole.height, self.deck.view))
                spot = "open" if to is None else self.glide_to(to)
        box = self.typed[1]
        if box.superview() is not home:  # the settings have come or gone meanwhile
            home.addSubview_(box)
            self.window.makeFirstResponder_(box)
        tall = box.cell().cellSize().height
        box.setFrame_(NSMakeRect(x - 2, y + (h - tall) / 2, w + 4, tall))  # the system keeps two points beside the letters
        box.setHidden_(spot not in ("open", None))

    def control_textView_doCommandBySelector_(self, _box, _view, what):
        """Enter and Esc in it."""
        if what in ("insertNewline:", "cancelOperation:"):
            self.clicked("save", None) if what == "insertNewline:" else self.escape()
            return True
        return False

    @objc.python_method
    def until_home(self, view, now, moment):
        """Work on another computer that is over keeps its line until the last of its workers has flown back to it."""
        before, self.out = self.out, panel.out(view, now)
        there, up = panel.trips(view, now), {m["id"] for m in view.get("machines") or [] if m.get("up")}
        self.homing = {k: h for k, h in self.homing.items() if moment < h[0] and k not in there}
        if self.trips is not None and self.window.isVisible() and not still():
            for key, line in before.items():
                was = self.trips.get(key, {})
                if key not in there and line["run"]["machine"] in up and was.get("cores") and "bar" in was:
                    ms = FLIGHT + (len(was["cores"]) - 1) * APART
                    self.homing[key] = (moment + ms, line)
                    AppKit.NSTimer.scheduledTimerWithTimeInterval_repeats_block_(ms + 0.01, False, lambda _t: self.window.isVisible() and self.refresh())
        return panel.homing(view, [line for _, line in self.homing.values()]) if self.homing else view

    @objc.python_method
    def travel(self, scene, look):
        """What has changed about the work on other computers since the last picture, shown as a journey; and every part that
        stands elsewhere now glides there."""
        before, self.trips = self.trips, scene.trips
        stands = {key: y for key, _, y, _, _ in scene.parts}
        if before is None and not self.shown.settings or not self.window.isVisible() or still():
            self.stood, self.glide = stands, None
        else:
            if stands != self.stood and self.ease.moving():  # what unfolds moves the rest itself
                self.stood, self.glide = stands, None
            elif stands != self.stood:
                was, part = self.on_the_way()
                old = {key: self.stood[key] + (was[key] - self.stood[key]) * (1 - part) ** 3 if key in was else self.stood[key] for key in self.stood}
                for key, win, *_ in self.last_parts:
                    if win and key in old:
                        old.setdefault(win, old[key])
                self.stood, self.glide = stands, (old, time.monotonic())
                self.go()
            tint = lambda cli: look.get(cli, look["soft"])
            for key, t in scene.trips.items():
                was = (before or {}).get(key, {})
                if t.get("trip") == panel.THERE and was.get("trip") not in panel.OUT and t.get("cores") and "bar" in t:
                    self.sky.fly(t["bar"], t["cores"], tint(t["cli"]), False)
                    self.go()
            for key, was in (before or {}).items():
                if was.get("trip") in panel.OUT and scene.trips.get(key, {}).get("trip") not in panel.OUT and was.get("cores") and "bar" in was:
                    self.sky.fly(scene.trips.get(key, was).get("bar", was["bar"]), was["cores"], tint(was["cli"]), True)
        self.last_parts = scene.parts
        self.trips = None if self.shown.settings else self.trips  # nothing flies to and from what the settings stand in for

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
        if whose := self.shown.account:  # it stays told as long as its actions show
            if any(g["cli"] == whose[0] and any(a["number"] == whose[1] for a in g["accounts"]) for g in groups):
                self.told[whose[0]] = whose[1]
            else:
                self.shown.account = self.shown.tile = None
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
        if self.hold and self.hold.kind == "tile" and (key := (self.hold.cli, self.hold.key)) in self.at:
            self.at = {**self.at, key: (self.held_x(), *self.at[key][1:])}
        if part >= 1:
            self.leaves = None
            if self.hold is None and self.landing is None and self.glide is None and self.going is None and not self.ease.moving() and not self.deck.moving(time.monotonic()) and not any(time.monotonic() < t + 0.05 for t in self.landed.values()):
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
        if self.hold and self.hold.kind not in ("tile", "order"):
            self.creep()
        self.refresh()

    @objc.python_method
    def lay_out(self, height, head, foot, above):
        self.size, width = (height, head, above or None), panel.WIDE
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
        self.rows.setFrame_(NSMakeRect(0, height - head - above, width, above))
        self.scroll.setFrame_(NSMakeRect(0, foot, width, height - head - foot - above))
        self.ends.setFrame_(NSMakeRect(0, foot, width, height - head - foot - above))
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
            if self.shown.account and self.shown.account[0] == about[0]:
                self.shown.account = self.shown.tile = None
        elif what == "machine":  # it can only be dragged
            return
        else:
            settings = self.shown.settings
            asked = self.shown.click(what, about, str(self.typed[1].stringValue()) if self.typed else "", time.monotonic())
            if self.shown.settings != settings:
                self.swapped()
            if asked:
                self.act(*asked)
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
