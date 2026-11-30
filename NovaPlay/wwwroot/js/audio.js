const SOUND_FILES = {
  nav: 'audio/nav.mp3',
  confirm: 'audio/confirm.mp3',
  back: 'audio/back.mp3',
  tab: 'audio/tab.mp3',
  launch: 'audio/launch.mp3',
  scandone: 'audio/scandone.mp3',
  error: 'audio/error.mp3'
};

class SoundEngine {
  constructor() {
    this.ctx = null;
    this.enabled = true;
    this.volume = 0.7;
    this.buffers = new Map();
    this.loading = false;

    // Background theme & prepared ambient
    this.themeAudio = null;
    this.currentThemeUrl = null;
    this.musicDebounce = null;
    this.ambientNodes = null;
    this.ambientGain = null;
    this.ambientActive = false;
    this.fadeTimers = new Set();
  }

  ensureCtx() {
    if (!this.enabled) return null;
    if (!this.ctx) {
      const AudioCtx = window.AudioContext || window.webkitAudioContext;
      if (AudioCtx) this.ctx = new AudioCtx();
    }
    if (this.ctx && this.ctx.state === 'suspended') {
      this.ctx.resume().catch(() => {});
    }
    if (this.ctx && !this.loading) {
      this.loading = true;
      this.preloadAll();
    }
    return this.ctx;
  }

  async preloadAll() {
    for (const [key, url] of Object.entries(SOUND_FILES)) {
      try {
        const resp = await fetch(url);
        if (!resp.ok) continue;
        const arr = await resp.arrayBuffer();
        const decoded = await this.ctx.decodeAudioData(arr);
        this.buffers.set(key, decoded);
      } catch { }
    }
  }

  setConfig(enabled, volume) {
    this.enabled = enabled;
    this.volume = Math.max(0, Math.min(1, volume ?? 0.7));
    if (!this.enabled) {
      this.stopMusic();
    } else {
      this.ensureCtx();
      if (this.themeAudio && !this.themeAudio.paused) {
        this.themeAudio.volume = Math.min(1, 0.35 * this.volume);
      }
      if (this.ambientActive && this.ambientGain && this.ctx) {
        const now = this.ctx.currentTime;
        this.ambientGain.gain.cancelScheduledValues(now);
        this.ambientGain.gain.setTargetAtTime(0.08 * this.volume, now, 0.2);
      }
    }
  }

  playKey(key) {
    if (!this.enabled) return;
    const ctx = this.ensureCtx();
    if (!ctx) return;
    const now = ctx.currentTime;
    const vol = Math.min(1, Math.max(0.02, this.volume));

    const tone = (freq, endFreq, dur, gainPeak, type = 'sine', delay = 0) => {
      const osc = ctx.createOscillator();
      const gain = ctx.createGain();
      const filter = ctx.createBiquadFilter();
      filter.type = 'lowpass';
      filter.frequency.setValueAtTime(2200, now + delay);

      osc.type = type;
      osc.frequency.setValueAtTime(freq, now + delay);
      if (endFreq && endFreq !== freq) {
        osc.frequency.exponentialRampToValueAtTime(endFreq, now + delay + dur);
      }

      gain.gain.setValueAtTime(0.0001, now + delay);
      gain.gain.linearRampToValueAtTime(gainPeak * vol, now + delay + 0.006);
      gain.gain.exponentialRampToValueAtTime(0.0001, now + delay + dur);

      osc.connect(filter);
      filter.connect(gain);
      gain.connect(ctx.destination);
      osc.start(now + delay);
      osc.stop(now + delay + dur + 0.02);
    };

    switch (key) {
      case 'nav':
        // Soft minimal tick
        tone(520, 410, 0.042, 0.09, 'sine');
        break;
      case 'tab':
        // Gentle airy shift
        tone(440, 587.33, 0.07, 0.08, 'sine');
        break;
      case 'confirm':
        // Clean glass droplet
        tone(587.33, 587.33, 0.08, 0.11, 'sine', 0);
        tone(880, 880, 0.13, 0.09, 'sine', 0.032);
        break;
      case 'back':
        // Soft descending echo
        tone(523.25, 349.23, 0.095, 0.09, 'sine');
        break;
      case 'launch':
        // Warm minimal chord
        tone(261.63, 261.63, 0.42, 0.11, 'sine', 0);
        tone(392.0, 392.0, 0.42, 0.08, 'sine', 0.02);
        tone(523.25, 523.25, 0.48, 0.07, 'triangle', 0.04);
        break;
      case 'scandone':
        // Light ascending chime
        tone(523.25, 523.25, 0.09, 0.08, 'sine', 0);
        tone(659.25, 659.25, 0.10, 0.08, 'sine', 0.055);
        tone(783.99, 783.99, 0.16, 0.09, 'sine', 0.11);
        break;
      case 'error':
        // Muted soft low double-tap
        tone(220, 175, 0.085, 0.10, 'sine', 0);
        tone(175, 145, 0.11, 0.09, 'sine', 0.08);
        break;
    }
  }

  // ─── PS5-STYLE PREPARED AMBIENT SYNTH ──────────────────────────────────────
  startAmbient() {
    if (!this.enabled) return;
    const ctx = this.ensureCtx();
    if (!ctx) return;

    if (!this.ambientNodes) {
      const master = ctx.createGain();
      master.gain.setValueAtTime(0, ctx.currentTime);

      const filter = ctx.createBiquadFilter();
      filter.type = 'lowpass';
      filter.frequency.setValueAtTime(420, ctx.currentTime);
      filter.Q.setValueAtTime(1.2, ctx.currentTime);

      const lfo = ctx.createOscillator();
      const lfoGain = ctx.createGain();
      lfo.frequency.setValueAtTime(0.11, ctx.currentTime);
      lfoGain.gain.setValueAtTime(180, ctx.currentTime);
      lfo.connect(lfoGain);
      lfoGain.connect(filter.frequency);
      lfo.start();

      const freqs = [130.81, 196.0, 246.94, 293.66];
      const oscs = freqs.map((f, i) => {
        const osc = ctx.createOscillator();
        osc.type = i % 2 === 0 ? 'sine' : 'triangle';
        osc.frequency.setValueAtTime(f, ctx.currentTime);
        osc.detune.setValueAtTime((i - 1.5) * 6, ctx.currentTime);
        const g = ctx.createGain();
        g.gain.setValueAtTime(0.22 / freqs.length, ctx.currentTime);
        osc.connect(g);
        g.connect(filter);
        osc.start();
        return osc;
      });

      filter.connect(master);
      master.connect(ctx.destination);
      this.ambientGain = master;
      this.ambientNodes = { oscs, lfo };
    }

    this.ambientActive = true;
    const now = ctx.currentTime;
    this.ambientGain.gain.cancelScheduledValues(now);
    this.ambientGain.gain.setValueAtTime(this.ambientGain.gain.value, now);
    this.ambientGain.gain.linearRampToValueAtTime(0.09 * this.volume, now + 0.8);
  }

  fadeOutAmbient() {
    this.ambientActive = false;
    if (this.ambientGain && this.ctx) {
      const now = this.ctx.currentTime;
      this.ambientGain.gain.cancelScheduledValues(now);
      this.ambientGain.gain.setValueAtTime(this.ambientGain.gain.value, now);
      this.ambientGain.gain.linearRampToValueAtTime(0, now + 0.35);
    }
  }

  // ─── GAME SIGNATURE MUSIC + SMOOTH CROSSFADE LOOP ──────────────────────────
  scheduleGameMusic(themeUrl) {
    if (this.musicDebounce) clearTimeout(this.musicDebounce);
    if (!this.enabled) return;

    this.musicDebounce = setTimeout(() => {
      this.musicDebounce = null;
      this.playGameMusic(themeUrl);
    }, 450);
  }

  playGameMusic(themeUrl) {
    if (this.musicDebounce) {
      clearTimeout(this.musicDebounce);
      this.musicDebounce = null;
    }
    if (!this.enabled || this.pausedByMinimize) return;

    if (!themeUrl) {
      this.fadeOutTheme();
      this.startAmbient();
      return;
    }

    if (this.currentThemeUrl === themeUrl && this.themeAudio && !this.themeAudio.paused) {
      this.fadeOutAmbient();
      return;
    }

    this.fadeOutAmbient();
    this.fadeOutTheme(() => {
      if (!this.enabled) return;
      this.startThemeTrack(themeUrl);
    });
  }

  startThemeTrack(themeUrl) {
    this.currentThemeUrl = themeUrl;
    const audio = new Audio(themeUrl);
    audio.loop = false;
    audio.volume = 0;
    this.themeAudio = audio;

    const targetVol = Math.min(1, 0.35 * this.volume);
    let crossfadeTriggered = false;

    const onTimeUpdate = () => {
      if (crossfadeTriggered || this.themeAudio !== audio) return;
      if (audio.duration > 3 && audio.currentTime >= audio.duration - 1.6) {
        crossfadeTriggered = true;
        audio.removeEventListener('timeupdate', onTimeUpdate);
        // Smoothly crossfade out ending instance and fade in fresh loop instance
        this.fadeVolume(audio, audio.volume, 0, 1400, () => {
          audio.pause();
          audio.src = '';
        });
        if (this.enabled && this.currentThemeUrl === themeUrl) {
          this.startThemeTrack(themeUrl);
        }
      }
    };

    audio.addEventListener('timeupdate', onTimeUpdate);
    audio.addEventListener('ended', () => {
      if (!crossfadeTriggered && this.themeAudio === audio && this.enabled && this.currentThemeUrl === themeUrl) {
        this.startThemeTrack(themeUrl);
      }
    });

    audio.play().then(() => {
      this.fadeVolume(audio, 0, targetVol, 900);
    }).catch(() => {
      if (this.themeAudio === audio) {
        this.themeAudio = null;
        this.currentThemeUrl = null;
        this.startAmbient();
      }
    });
  }

  fadeOutTheme(onDone) {
    if (!this.themeAudio) {
      this.currentThemeUrl = null;
      onDone?.();
      return;
    }
    const old = this.themeAudio;
    this.themeAudio = null;
    this.currentThemeUrl = null;
    this.fadeVolume(old, old.volume, 0, 350, () => {
      old.pause();
      old.src = '';
      onDone?.();
    });
  }

  fadeVolume(audio, from, to, ms, onDone) {
    const steps = Math.max(8, Math.round(ms / 40));
    const stepMs = ms / steps;
    let cur = 0;
    const id = setInterval(() => {
      cur++;
      const t = cur / steps;
      try {
        audio.volume = Math.max(0, Math.min(1, from + (to - from) * t));
      } catch { }
      if (cur >= steps) {
        clearInterval(id);
        this.fadeTimers.delete(id);
        onDone?.();
      }
    }, stepMs);
    this.fadeTimers.add(id);
  }

  stopMusic() {
    if (this.musicDebounce) { clearTimeout(this.musicDebounce); this.musicDebounce = null; }
    for (const id of this.fadeTimers) clearInterval(id);
    this.fadeTimers.clear();
    this.fadeOutAmbient();
    this.fadeOutTheme();
  }

  pauseForMinimize() {
    this.pausedByMinimize = true;
    if (this.musicDebounce) { clearTimeout(this.musicDebounce); this.musicDebounce = null; }
    if (this.themeAudio && !this.themeAudio.paused) {
      this.wasPlayingTheme = true;
      this.themeAudio.pause();
    }
    if (this.ambientActive) {
      this.wasAmbient = true;
      this.fadeOutAmbient();
    }
  }

  resumeFromMinimize() {
    if (!this.pausedByMinimize) return;
    this.pausedByMinimize = false;
    if (!this.enabled) return;
    if (this.wasPlayingTheme && this.themeAudio) {
      this.wasPlayingTheme = false;
      this.themeAudio.play().catch(() => {});
    } else if (this.wasAmbient) {
      this.wasAmbient = false;
      this.startAmbient();
    }
  }

  playNav() { this.playKey('nav'); }
  playTab() { this.playKey('tab'); }
  playConfirm() { this.playKey('confirm'); }
  playBack() { this.playKey('back'); }
  playLaunch() { this.stopMusic(); this.playKey('launch'); }
  playScanDone() { this.playKey('scandone'); }
  playError() { this.playKey('error'); }
}

export const sound = new SoundEngine();

document.addEventListener('visibilitychange', () => {
  if (document.hidden) sound.pauseForMinimize();
  else sound.resumeFromMinimize();
});
