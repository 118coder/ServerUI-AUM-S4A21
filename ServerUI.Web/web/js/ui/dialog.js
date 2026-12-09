/* ==========================================================================
   ui/dialog.js — 宿主询问对话框（协议新增项）
   宿主推送 { type:'ask', payload:{ id, title, text, level, buttons:[{text,value,primary,kind}], input } }
   前端弹出主题化模态，回答 window.__bridge.call('dialog.answer', { id, result, input })
   ========================================================================== */

import { call } from '../bridge.js';
import { openModal } from './modal.js';

const queue = [];
let showing = false;

/**
 * 把宿主下发的按钮规范化为 openModal 需要的 {text,value,primary,kind} 对象。
 * 宿主 AskAsync 下发的是字符串数组 + labels:{yes,no,ok,cancel}，
 * 直接丢给 openModal 会因缺少 text/value 出现「空白按钮」。这里统一转换。
 */
function normalizeButtons(raw, labels) {
  const map = labels || {};
  const defaults = { yes: '是', no: '否', ok: '确定', cancel: '取消' };
  const labelOf = (v) => map[v] || defaults[v] || String(v);
  if (!raw || !raw.length) return [{ text: '确定', value: 'ok', primary: true }];
  if (typeof raw[0] === 'string') {
    return raw.map((v) => ({
      text: labelOf(v),
      value: v,
      primary: v === 'yes' || v === 'ok',
      kind: v === 'cancel' ? '' : '',
    }));
  }
  return raw;
}

function next() {
  if (showing || queue.length === 0) return;
  showing = true;
  const ask = queue.shift();
  const opt = {
    title: ask.title || '提示',
    text: ask.text || '',
    level: ask.level || 'info',
    buttons: normalizeButtons(ask.buttons, ask.labels),
    input: ask.input || null,
  };
  openModal(opt).then(res => {
    call('dialog.answer', { id: ask.id, result: res.value, input: res.input }).catch(() => { });
    showing = false;
    next();
  }).catch(() => {
    call('dialog.answer', { id: ask.id, result: null }).catch(() => { });
    showing = false;
    next();
  });
}

/** 收到宿主 ask 推送时调用。 */
export function handleAsk(payload) {
  if (!payload || payload.id === undefined) return;
  // 宿主已带默认超时；这里立刻入队，保证不阻塞推送线程语义
  queue.push({
    id: payload.id,
    title: payload.title,
    text: payload.text,
    level: payload.level,
    buttons: payload.buttons,
    labels: payload.labels,
    input: payload.input,
  });
  next();
}
