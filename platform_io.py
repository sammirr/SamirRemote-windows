"""Real screen capture (mss) and mouse/keyboard (pynput)."""


class MssCapture:
    """Each thread must open its own instance (mss is thread-bound on Windows)."""

    def __enter__(self):
        import mss
        self.sct = mss.mss()
        return self

    def __exit__(self, *a):
        try:
            self.sct.close()
        except Exception:
            pass

    def monitors(self):
        # 0 = all screens together, 1.. = individual monitors
        return [dict(m) for m in self.sct.monitors]

    def grab(self, mon):
        shot = self.sct.grab(mon)
        return shot.size, shot.bgra


class PynputInput:
    def __init__(self):
        from pynput.keyboard import Controller as KC, Key
        from pynput.mouse import Button, Controller as MC
        self.Key = Key
        self.buttons = {"left": Button.left, "right": Button.right, "middle": Button.middle}
        self.mouse = MC()
        self.kb = KC()
        self.down_keys = set()
        self.down_buttons = set()

    def move(self, x, y):
        self.mouse.position = (x, y)

    def button(self, name, down):
        b = self.buttons.get(name)
        if b is None:
            return
        if down:
            self.mouse.press(b)
            self.down_buttons.add(name)
        else:
            self.mouse.release(b)
            self.down_buttons.discard(name)

    def scroll(self, dy):
        self.mouse.scroll(0, dy)

    def _key(self, special, ch):
        if special:
            return getattr(self.Key, special, None)
        if isinstance(ch, str) and len(ch) == 1:
            return ch
        return None

    def key(self, down, special=None, ch=None):
        k = self._key(special, ch)
        if k is None:
            return
        if down:
            self.kb.press(k)
            self.down_keys.add(k)
        else:
            self.kb.release(k)
            self.down_keys.discard(k)

    def release_all(self):
        """So Ctrl/Shift and mouse buttons don't stay 'stuck' when the connection drops suddenly."""
        for k in list(self.down_keys):
            try:
                self.kb.release(k)
            except Exception:
                pass
        self.down_keys.clear()
        for b in list(self.down_buttons):
            try:
                self.mouse.release(self.buttons[b])
            except Exception:
                pass
        self.down_buttons.clear()
