import { API, D, PANEL_HEADERS, bridge, h, haptic, t, toast } from '../main.js';
import { W } from '../registry.js';

// ---------------------------------------------------------------- dsh voice
// Tap the microphone, speak (Chinese), see the text on the panel, then tap the send button:
// the text is submitted to the current DSH chat session as a user message. Speech is
// transcribed on the computer's local providers through the agent (/api/dsh/stt → the
// gateway's phonebox-bridge route → SenseVoice), so no speech service is needed on the phone.
// The app records natively (window.Android recordStart/recordStop: the WebView's file://
// origin is not a secure context, and the panel transport carries no request bodies) and
// does the whole transcription round trip, calling window.onDshVoice with the result.

const MAX_MS = 30_000; // one recording at most half a minute
const TARGET_RATE = 16_000;

W.dshvoice = {
  needs: ['push', 'tick'],
  create(box, { o, page, w }) {
    box.classList.add('dc', 'dvv');
    const mic = h('button', 'dc-mic', '🎙');
    mic.setAttribute('aria-label', '开始说话');
    const send = h('button', 'dv-send', '发送');
    send.setAttribute('aria-label', '发送到 DSH');
    // the header is the current-conversation card: the same DSH session this widget talks to
    const head = h('div', 'dv-head');
    const title = h('div', 'dv-title', '当前对话');
    const status = h('div', 'dv-status', '');
    head.append(title, status);
    const said = h('div', 'dc-text');
    const note = h('div', 'dv-note', '点麦克风说话 · 再点结束 · 发送到对话');
    const row = h('div', 'dv-row', mic, send);
    box.append(head, said, row, note);

    const renderHead = () => {
      const item = D.push && Object.prototype.hasOwnProperty.call(D.push, 'dsh.current') ? D.push['dsh.current'] : null;
      const data = item?.data;
      title.textContent = (data && data.value) || '当前对话';
      status.textContent = data && data.sub ? String(data.sub).split(' · ')[0] : '';
      status.style.color = (data && data.color) || '';
    };
    renderHead();

    let alive = true, text = '';
    const say = (s) => { note.textContent = s; };

    let recording = false;

    function startRecording() {
      if (!bridge?.recordStart || !bridge?.recordStop) { say('此手机不支持录音'); return; }
      if (!bridge.recordStart()) { say('麦克风权限请求中或打开失败，请再点一次'); return; }
      recording = true;
      mic.classList.add('on');
      said.textContent = '';
      text = '';
      say('正在聆听…（再点麦克风结束）');
    }

    function stopRecording() {
      if (!recording) return;
      recording = false;
      mic.classList.remove('on');
      say('识别中…');
      // the app does the whole round trip (recording → agent → the computer's speech-to-text)
      // and calls window.onDshVoice below; the panel transport carries no request bodies.
      bridge.recordStop();
    }

    window.onDshVoice = (kind, value) => {
      if (!alive) return;
      if (kind === 'text') {
        text = (value || '').trim();
        said.textContent = text;
        say(text ? '点击发送按钮送到 DSH' : '没有识别到内容');
      } else {
        say('');
        toast(value || '识别失败', 'err');
      }
    };

    mic.onclick = () => {
      haptic();
      if (recording) { stopRecording(); return; }
      startRecording();
    };

    send.onclick = async () => {
      haptic();
      if (!text.trim()) { say('没有可发送的文字'); return; }
      say('发送中…');
      try {
        const r = await fetch(`${API}/dsh/send?text=${encodeURIComponent(text)}`, { method: 'POST', cache: 'no-store',
          headers: PANEL_HEADERS });
        if (!r.ok) {
          let error = 'HTTP ' + r.status;
          try { error = (await r.json()).error || error; } catch (_) {}
          throw new Error(error);
        }
        if (alive) { say('已发送到 DSH 对话'); said.textContent = ''; text = ''; }
      } catch (e) {
        if (alive) { say(''); toast(e?.message || '发送失败', 'err'); }
      }
    };

    return {
      update() { renderHead(); /* the MAX_MS cap stops a recording by itself */ },
      destroy() {
        alive = false;
        if (recording) { recording = false; bridge?.recordStop && bridge.recordStop(); }
      },
    };
  },
};
