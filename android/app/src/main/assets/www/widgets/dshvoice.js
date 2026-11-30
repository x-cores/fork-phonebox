import { API, PANEL_HEADERS, bridge, h, haptic, icon, t, toast } from '../main.js';
import { W } from '../registry.js';

// ---------------------------------------------------------------- dsh voice
// Tap the microphone, speak (Chinese), see the text on the panel, then tap the send button:
// the text is submitted to the current DSH chat session as a user message, through the agent
// (/api/dsh/send → the gateway's phonebox-bridge route). Speech uses the phone's own
// recognizer like the Dictation widget; nothing is sent until the send button is tapped.

const sessions = new Map();

W.dshvoice = {
  needs: ['tick'],
  create(box, { o, page, w }) {
    box.classList.add('dc');
    const mic = h('button', 'dc-mic', icon('mic'));
    mic.setAttribute('aria-label', '开始说话');
    const send = h('button', 'dv-send', icon('send'));
    send.setAttribute('aria-label', '发送到 DSH');
    const said = h('div', 'dc-text');
    const note = h('div', 'dc-note', '点击麦克风开始说话');
    const row = h('div', 'dv-row', mic, send);
    box.append(row, said, note);

    let alive = true, session = 0, text = '';
    const can = !!(bridge && bridge.listen && bridge.canListen);
    const say = (s) => { note.textContent = s; };

    const done = () => { sessions.delete(session); session = 0; mic.classList.remove('on'); };

    async function submit() {
      if (!text.trim()) { say('没有可发送的文字'); return; }
      const query = encodeURIComponent(text);
      if (query.length > 12_000) { say('文字太长'); return; }
      say('发送中…');
      const ctl = new AbortController();
      const timer = setTimeout(() => ctl.abort(), 30_000);
      try {
        const r = await fetch(`${API}/dsh/send?text=${query}`, { method: 'POST', cache: 'no-store', signal: ctl.signal,
          headers: PANEL_HEADERS });
        if (!r.ok) {
          let error = 'HTTP ' + r.status;
          try { error = (await r.json()).error || error; } catch (_) {}
          throw new Error(error);
        }
        if (alive) { say('已发送到 DSH 对话'); said.textContent = ''; text = ''; }
      } catch (e) {
        if (alive) { say(''); toast(e?.message || '发送失败', 'err'); }
      } finally { clearTimeout(timer); }
    }

    function onSpeech(kind, value) {
      if (!alive) return;
      if (kind === 'ready') { say('正在聆听…'); }
      else if (kind === 'partial') said.textContent = value;
      else if (kind === 'final') {
        done();
        text = value;
        said.textContent = value;
        say(value.trim() ? '点击发送按钮送到 DSH' : '没有识别到内容');
      } else if (kind === 'error') {
        done();
        say(value === 'cancelled' ? '点击麦克风开始说话' : '识别失败，再试一次');
      }
    }

    mic.onclick = () => {
      haptic();
      if (!can) { say('此手机不支持语音识别'); return; }
      if (session) { bridge.stopListening(session); return; }
      if (!bridge.canListen()) { say('语音识别不可用'); return; }
      // Chinese only, as this panel is used in Chinese
      session = bridge.listen('zh-CN', false) || 0;
      if (!session) return;
      sessions.set(session, onSpeech);
      mic.classList.add('on');
      said.textContent = '';
      text = '';
      say('正在聆听…');
    };

    send.onclick = () => { haptic(); submit(); };

    if (!can) say('此手机不支持语音识别');

    return {
      update() { /* the recognizer's own timeout ends a session; nothing to poll */ },
      destroy() {
        alive = false;
        if (session) bridge.cancelListening(session);
        done();
      },
    };
  },
};
