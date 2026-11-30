const XINPUT = {
  UP: 0x0001,
  DOWN: 0x0002,
  LEFT: 0x0004,
  RIGHT: 0x0008,
  START: 0x0010,
  BACK: 0x0020,
  LB: 0x0100,
  RB: 0x0200,
  A: 0x1000,
  B: 0x2000,
  X: 0x4000,
  Y: 0x8000
};

export class InputManager {
  constructor(onAction, onConnectionChange) {
    this.onAction = onAction;
    this.onConnectionChange = onConnectionChange;
    this.xinputConnected = false;
    this.webGpConnected = false;

    this.prevActions = new Set();
    this.holdTimers = new Map();
    this.rafId = null;

    this.bindKeyboard();
    this.startWebGamepadLoop();
  }

  bindKeyboard() {
    window.addEventListener('keydown', (e) => {
      const tag = document.activeElement?.tagName;
      const inInput = tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT';

      if (e.key === 'Escape') {
        if (inInput) document.activeElement.blur();
        this.onAction('back');
        return;
      }

      if (inInput) return;

      switch (e.key) {
        case 'ArrowLeft': case 'a': case 'A':
          e.preventDefault(); this.onAction('left'); break;
        case 'ArrowRight': case 'd': case 'D':
          e.preventDefault(); this.onAction('right'); break;
        case 'ArrowUp': case 'w': case 'W':
          e.preventDefault(); this.onAction('up'); break;
        case 'ArrowDown': case 's': case 'S':
          e.preventDefault(); this.onAction('down'); break;
        case 'Enter': case ' ':
          e.preventDefault(); this.onAction('confirm'); break;
        case 'Backspace':
          e.preventDefault(); this.onAction('back'); break;
        case 'q': case 'Q':
          e.preventDefault(); this.onAction('tabPrev'); break;
        case 'e': case 'E':
          e.preventDefault(); this.onAction('tabNext'); break;
        case 'i': case 'I':
          e.preventDefault(); this.onAction('details'); break;
        case 'f': case 'F':
          e.preventDefault(); this.onAction('favorite'); break;
        case 'p': case 'P':
          e.preventDefault(); this.onAction('menu'); break;
      }
    });
  }

  handleXInput(snap) {
    if (snap.connected !== this.xinputConnected) {
      this.xinputConnected = snap.connected;
      this.notifyConnection();
    }
    if (!snap.connected) return;

    const active = new Set();
    const b = snap.buttons;
    if ((b & XINPUT.LEFT) || snap.leftX < -0.45) active.add('left');
    if ((b & XINPUT.RIGHT) || snap.leftX > 0.45) active.add('right');
    if ((b & XINPUT.UP) || snap.leftY > 0.45) active.add('up');
    if ((b & XINPUT.DOWN) || snap.leftY < -0.45) active.add('down');

    if (b & XINPUT.A) active.add('confirm');
    if (b & XINPUT.B) active.add('back');
    if (b & XINPUT.X) active.add('details');
    if (b & XINPUT.Y) active.add('favorite');
    if (b & XINPUT.LB) active.add('tabPrev');
    if (b & XINPUT.RB) active.add('tabNext');
    if (b & XINPUT.START) active.add('menu');

    this.processActiveSet(active);
  }

  startWebGamepadLoop() {
    const tick = () => {
      if (!this.xinputConnected) {
        const pads = navigator.getGamepads ? navigator.getGamepads() : [];
        const gp = Array.from(pads).find(p => p && p.connected);
        const isConn = !!gp;
        if (isConn !== this.webGpConnected) {
          this.webGpConnected = isConn;
          this.notifyConnection(gp?.id || '');
        }
        if (gp) {
          const active = new Set();
          const lx = gp.axes[0] || 0;
          const ly = gp.axes[1] || 0;
          if (gp.buttons[14]?.pressed || lx < -0.45) active.add('left');
          if (gp.buttons[15]?.pressed || lx > 0.45) active.add('right');
          if (gp.buttons[12]?.pressed || ly < -0.45) active.add('up');
          if (gp.buttons[13]?.pressed || ly > 0.45) active.add('down');

          if (gp.buttons[0]?.pressed) active.add('confirm');
          if (gp.buttons[1]?.pressed) active.add('back');
          if (gp.buttons[2]?.pressed) active.add('details');
          if (gp.buttons[3]?.pressed) active.add('favorite');
          if (gp.buttons[4]?.pressed) active.add('tabPrev');
          if (gp.buttons[5]?.pressed) active.add('tabNext');
          if (gp.buttons[9]?.pressed) active.add('menu');

          this.processActiveSet(active);
        }
      }
      this.rafId = requestAnimationFrame(tick);
    };
    this.rafId = requestAnimationFrame(tick);
  }

  processActiveSet(active) {
    const now = performance.now();
    const repeatable = new Set(['left', 'right', 'up', 'down']);

    for (const act of active) {
      if (!this.prevActions.has(act)) {
        this.onAction(act);
        if (repeatable.has(act)) {
          this.holdTimers.set(act, now + 340);
        }
      } else if (repeatable.has(act)) {
        const nextFire = this.holdTimers.get(act) || Infinity;
        if (now >= nextFire) {
          this.onAction(act);
          this.holdTimers.set(act, now + 115);
        }
      }
    }

    for (const prev of this.prevActions) {
      if (!active.has(prev)) {
        this.holdTimers.delete(prev);
      }
    }
    this.prevActions = active;
  }

  notifyConnection(padName = '') {
    const connected = this.xinputConnected || this.webGpConnected;
    const isPs = padName.toLowerCase().includes('dualsense') || padName.toLowerCase().includes('dualshock') || padName.toLowerCase().includes('sony');
    this.onConnectionChange(connected, isPs ? 'ps' : 'xbox');
  }
}
