/* ==========================================================================
   pages/mod.js — 扩展管理（MOD 合集 + DLL 插件，正式合并为一页）
     · 顶部两个标签页：MOD 合集 / DLL 插件；
     · MOD：识别统一 ZIP 合集、子项开关、拖拽排序（越靠前越先读取/使用）、齿轮参数、应用/清除；
     · DLL：原「DLL 扩展」页（受管 8 插件 + 自定义扩展 + 排序 + 编辑配置 + 新DLL安装）；
     · 两者对 GameGaurd.ini 的写入已统一：MOD 携带的 DLL 会并入 [Plugins]，不再与 DLL 页互相覆盖。
   ========================================================================== */

import { h, icon, clear } from '../ui/dom.js';
import { createSwitch } from '../ui/switch.js';
import { createOverlay } from '../ui/overlay.js';
import { confirmModal } from '../ui/modal.js';
import { openFileBrowser } from '../ui/filebrowser.js';
import { toast } from '../ui/toast.js';
import { call } from '../bridge.js';
import { renderDll, refreshDllIfActive } from './dll.js';

const SUB = '统一 ZIP 合集 + DLL 插件 · MOD 勾选后「应用」生成运行方案；DLL 勾选即写入 GameGaurd.ini';
const OP_NOTE = 'MOD 必须是 90JP 统一格式压缩包（根 version.json + 子项目录）。应用会合并 PVF 并覆盖客户端 Script.pvf（自动备份）。';
const OP_NOTE_SHORT = '行首手柄拖拽排序：越靠前越先读取/使用（同路径 PVF 取靠前）；应用会覆盖客户端 Script.pvf（自动备份）';

let mounted = null;
let endDragHook = null;
let activeTab = 'mod';
let dllRendered = false;
window.addEventListener('blur', () => { if (endDragHook) endDragHook(); });

export function renderMod(pageEl, ctx) {
  const log = ctx.log;
  const wrap = h('div.dll-page.mod-page');
  const say = (lv, t) => { if (log && log.append) log.append(lv, t); };

  let state = null;
  let busy = false;
  let dragging = null;

  // ---------------- 外层页头 + 标签页 ----------------
  wrap.appendChild(h('div.page-head', [
    h('div.ph-text', [
      h('div.page-title', { text: '扩展管理' }),
      h('div.page-sub', { text: SUB }),
    ]),
  ]));

  const tabMod = h('button.mod-tab', { type: 'button', dataset: { modtab: 'mod' }, text: 'MOD 合集' });
  const tabDll = h('button.mod-tab', { type: 'button', dataset: { modtab: 'dll' }, text: 'DLL 插件' });
  const tabs = h('div.mod-tabs', [tabMod, tabDll]);
  wrap.appendChild(tabs);

  // ---------------- MOD 标签内容 ----------------
  const modHost = h('div.mod-host', { dataset: { host: 'mod' } });

  const btnOpen = h('button.btn.sm', { type: 'button' }, [icon('folder'), h('span', { text: '打开 MOD 目录' })]);
  const btnImport = h('button.btn.sm', { type: 'button' }, [icon('archive'), h('span', { text: '导入合集' })]);
  const btnRefresh = h('button.btn.sm', { type: 'button' }, [icon('refresh'), h('span', { text: '刷新' })]);
  btnOpen.addEventListener('click', () => call('mod.openDir', {}).catch(e => say('error', String(e.message || e))));
  btnImport.addEventListener('click', doImport);
  btnRefresh.addEventListener('click', () => { say('secondary', '>>> [MOD] 刷新'); refresh(true); });

  modHost.appendChild(h('div.page-head.mod-inner-head', [btnOpen, btnImport, btnRefresh]));

  const scroll = h('div.dll-scroll.mod-scroll');
  const empty = h('div.mod-empty', {
    style: { display: 'none' },
    text: '还没有任何 MOD 合集。\n\n把作者提供的 .zip 放到「MOD 目录」后点【刷新】，或点【导入合集】选择本地 ZIP。\n（本机已附带示例：示例-赛丽亚商店珊瑚果冻.zip）'
  });
  modHost.appendChild(h('div.card.dll-card', [scroll, empty]));

  const btnBuild = h('button.btn.primary', { type: 'button', text: '应用 MOD' });
  const btnClear = h('button.btn.danger', { type: 'button', text: '清除 MOD' });
  btnBuild.addEventListener('click', doBuild);
  btnClear.addEventListener('click', doClear);
  modHost.appendChild(h('div.dll-ops', [
    btnBuild, btnClear,
    h('div.dll-opnote', { text: OP_NOTE_SHORT, 'data-tip': OP_NOTE }),
  ]));
  const statusEl = h('div.dll-status', { text: '正在读取 MOD…' });
  modHost.appendChild(statusEl);

  wrap.appendChild(modHost);

  // ---------------- DLL 标签内容（惰性渲染原 DLL 扩展页） ----------------
  const dllHost = h('div.mod-host.mod-tab-dll', { dataset: { host: 'dll' }, style: { display: 'none' } });
  wrap.appendChild(dllHost);

  function setStatus(t) { statusEl.textContent = t || ''; }

  function switchTab(tab) {
    activeTab = (tab === 'dll') ? 'dll' : 'mod';
    tabMod.classList.toggle('active', activeTab === 'mod');
    tabDll.classList.toggle('active', activeTab === 'dll');
    modHost.style.display = activeTab === 'mod' ? '' : 'none';
    dllHost.style.display = activeTab === 'dll' ? '' : 'none';
    if (activeTab === 'dll') {
      if (!dllRendered) { renderDll(dllHost, ctx); dllRendered = true; }
      else { refreshDllIfActive(); }
    } else {
      refresh(false);
    }
  }
  tabMod.addEventListener('click', () => switchTab('mod'));
  tabDll.addEventListener('click', () => switchTab('dll'));

  // ---------------- MOD 渲染 ----------------
  function render() {
    clear(scroll);
    if (!state) return;
    const cols = state.collections || [];
    if (!cols.length) {
      empty.style.display = '';
      setStatus(state.status || '暂无 MOD');
      return;
    }
    empty.style.display = 'none';

    for (const c of cols) {
      const block = h('div.mod-collection', { dataset: { cid: c.id || '' } });
      block.appendChild(h('div.mod-col-head', [
        h('span.mod-col-name', { text: c.name || c.fileName }),
        h('span.mod-col-meta', { text: 'v' + (c.version || '?') + (c.author ? ' · ' + c.author : '') }),
        h('span.mod-col-badge' + (c.valid ? '.ok' : '.bad'), { text: c.valid ? '结构正常' : '有问题' }),
      ]));
      if (c.description) block.appendChild(h('div.mod-col-desc', { text: c.description }));
      for (const i of (c.issues || [])) block.appendChild(issueEl(i));

      const mods = c.modules || [];
      if (mods.length > 1) {
        block.appendChild(h('div.mod-col-desc', { text: '拖动行首手柄调整顺序 · 越靠前越先读取/使用（同路径 PVF 取靠前）' }));
      }
      const modsWrap = h('div.mod-mods', { dataset: { cid: c.id || '' } });
      mods.forEach((m, i) => modsWrap.appendChild(moduleRow(m, c, i, modsWrap)));
      block.appendChild(modsWrap);

      scroll.appendChild(block);
    }
    setStatus(state.status || '');
  }

  function issueEl(i) {
    const text = (i.where ? '[' + i.where + '] ' : '') + i.message;
    return h('div.mod-issue.' + (i.level === 'blocker' ? 'blocker' : i.level === 'major' ? 'major' : 'minor'), { text: '· ' + text });
  }

  function moduleRow(m, c, index, container) {
    const row = h('div.mod-row' + (m.blocked ? '.blocked' : ''), { dataset: { id: m.id, cid: c.id || '' } });

    const grip = h('span.mod-grip', [icon('grip')]);
    grip.setAttribute('data-tip', '按住拖动调整顺序（越靠前越先使用）');
    wireHandle(grip, row, container, c);
    row.appendChild(grip);

    row.appendChild(h('span.mod-ord', { text: String(index + 1) }));

    const sw = createSwitch({
      checked: !!m.enabled,
      disabled: !!m.blocked,
      onChange: async (on) => {
        if (busy) return;
        try {
          const res = await call('mod.setEnabled', { id: m.id, on });
          if (res && res.ok !== false) { state = res; render(); }
        } catch (e) { toast('error', '切换失败：' + String(e.message || e)); }
      },
    });
    row.appendChild(h('div.mod-ctl', [sw.el]));
    row.appendChild(h('div.mod-name', { text: m.name || m.id, title: m.name }));
    row.appendChild(h('span.mod-type', { text: m.types || '—' }));
    row.appendChild(h('span.mod-ver', { text: 'v' + (m.version || '?') }));

    const desc = m.blocked
      ? ((m.issues || []).filter(x => x.level === 'blocker').map(x => x.message).join('；') || '校验未通过')
      : (m.description || (m.id ? '' : '缺少子项 ID'));
    row.appendChild(h('div.mod-desc' + (m.blocked ? '.blocked' : ''), { text: desc, title: desc }));

    const act = h('div.mod-act');
    if ((m.parameters || []).length > 0) {
      act.appendChild(h('button.btn.sm', {
        type: 'button', text: '齿轮', 'data-tip': '参数设置（' + m.parameters.length + ' 项）',
        onclick: () => openParams(m),
      }));
    }
    row.appendChild(act);
    return row;
  }

  // ---------------- 拖拽排序（合集内） ----------------
  const DRAG_THRESHOLD = 4;
  function dragRows(container) { return Array.from(container.children).filter((n) => n.dataset && n.dataset.id); }
  function orderOf(container) { return dragRows(container).map((n) => n.dataset.id); }

  async function commitOrder(container, collection) {
    const ids = orderOf(container);
    if (!state || !collection || !collection.id) { render(); return; }
    const col = (state.collections || []).find((x) => x.id === collection.id);
    const cur = col && col.modules ? col.modules.map((m) => m.id) : [];
    if (ids.join('|') === cur.join('|')) { render(); return; }
    try {
      const res = await call('mod.setOrder', { collectionId: collection.id, order: ids });
      if (res && res.ok !== false) {
        state = res;
        render();
        setStatus('已保存排序：越靠前越先读取/使用（同路径 PVF 取靠前）');
        say('secondary', '>>> [MOD] 已保存排序：' + (collection.name || collection.id));
        return;
      }
    } catch (e) { toast('error', '保存排序失败：' + String(e.message || e)); }
    render();
  }

  function rowBefore(container, y, row) {
    for (const r of dragRows(container)) {
      if (r === row) continue;
      const b = r.getBoundingClientRect();
      if (y < b.top + b.height / 2) return r;
    }
    return null;
  }
  function updateIndicator(container, y) {
    const row = dragging.row;
    const b = row.getBoundingClientRect();
    const above = y < b.top + b.height / 2;
    for (const r of dragRows(container)) {
      r.classList.toggle('drop-before', r === row && above);
      r.classList.toggle('drop-after', r === row && !above);
    }
  }
  function moveRow(container, y) {
    const row = dragging.row;
    let before = rowBefore(container, y, row);
    if (before === row) before = row.nextElementSibling;
    if (before) { if (row.nextElementSibling !== before) container.insertBefore(row, before); }
    else if (container.lastElementChild !== row) container.appendChild(row);
    updateIndicator(container, y);
    dragRows(container).forEach((r, i) => { const o = r.querySelector('.mod-ord'); if (o) o.textContent = String(i + 1); });
  }
  function clearVisual(container) {
    for (const r of dragRows(container)) r.classList.remove('drop-before', 'drop-after', 'dragging');
    container.classList.remove('dragging');
    document.body.classList.remove('mod-dragging');
  }
  function endDrag(commit) {
    const d = dragging;
    if (!d) return;
    dragging = null;
    detachDoc();
    try { if (d.container.hasPointerCapture && d.container.hasPointerCapture(d.pointerId)) d.container.releasePointerCapture(d.pointerId); } catch { }
    clearVisual(d.container);
    if (!d.started) return;
    if (commit !== false) commitOrder(d.container, d.collection);
  }
  function onDocMove(ev) {
    const d = dragging;
    if (!d || ev.pointerId !== d.pointerId) return;
    if (!d.started) {
      if (Math.abs(ev.clientY - d.startY) < DRAG_THRESHOLD && Math.abs(ev.clientX - d.startX) < DRAG_THRESHOLD) return;
      d.started = true;
      d.row.classList.add('dragging');
      d.container.classList.add('dragging');
      document.body.classList.add('mod-dragging');
    }
    moveRow(d.container, ev.clientY);
  }
  function onDocUp(ev) { const d = dragging; if (!d || (ev && ev.pointerId !== d.pointerId)) return; endDrag(true); }
  function attachDoc() {
    document.addEventListener('pointermove', onDocMove, true);
    document.addEventListener('pointerup', onDocUp, true);
    document.addEventListener('pointercancel', onDocUp, true);
  }
  function detachDoc() {
    document.removeEventListener('pointermove', onDocMove, true);
    document.removeEventListener('pointerup', onDocUp, true);
    document.removeEventListener('pointercancel', onDocUp, true);
  }
  function wireHandle(handle, row, container, collection) {
    handle.addEventListener('pointerdown', (ev) => {
      if (ev.button !== 0 || ev.isPrimary === false || dragging) return;
      ev.preventDefault();
      dragging = { pointerId: ev.pointerId, handle, row, container, collection, startX: ev.clientX, startY: ev.clientY, started: false };
      try { container.setPointerCapture(ev.pointerId); } catch { }
      attachDoc();
    });
  }
  endDragHook = () => endDrag(true);

  // ---------------- 齿轮参数 ----------------
  function openParams(m) {
    const ov = createOverlay({ title: (m.name || m.id) + ' · 参数设置', cls: 'ov-params', onRequestClose: () => ov.close() });
    const inputs = {};
    ov.body.appendChild(h('div.pick-note', { text: '作者开放的整数参数（齿轮）。保存后需点【应用 MOD】重新生成运行方案才生效。' }));
    for (const p of m.parameters) {
      const inp = h('input.mod-param-input', {
        type: 'number', min: String(p.min), max: String(p.max), value: String(p.value != null ? p.value : p.default),
      });
      inputs[p.id] = { el: inp, def: p };
      ov.body.appendChild(h('div.mod-param-row', [
        h('div.mod-param-label', [h('span', { text: p.label || p.id }), h('span.mod-param-tag', { text: p.path + '  ·  ' + p.tag })]),
        inp,
      ]));
    }
    ov.foot.appendChild(h('button.btn', { type: 'button', text: '取消', onclick: () => ov.close() }));
    ov.foot.appendChild(h('button.btn.primary', {
      type: 'button', text: '保存配置',
      onclick: async () => {
        const values = {};
        for (const id in inputs) {
          const { el, def } = inputs[id];
          let v = parseInt(el.value, 10);
          if (!Number.isFinite(v)) v = def.default;
          v = Math.max(def.min, Math.min(def.max, v));
          values[id] = String(v);
        }
        try {
          const res = await call('mod.saveParams', { id: m.id, values });
          if (res && res.ok) { toast('success', '参数已保存：' + (m.name || m.id)); ov.close(); await refresh(false); }
          else toast('error', '保存参数失败');
        } catch (e) { toast('error', '保存参数失败：' + String(e.message || e)); }
      },
    }));
  }

  // ---------------- 应用 / 清除 ----------------
  async function doBuild() {
    if (!state) return;
    if (!(state.collections || []).length) { toast('warning', '没有可应用的 MOD'); return; }
    const r = await confirmModal('应用 MOD',
      '将按当前勾选生成 MOD 运行方案（按列表顺序，越靠前越先读取/使用）：\n'
      + '  · 合并 PVF 到服务端与客户端 Script.pvf（客户端原文件自动备份）\n'
      + '  · 复制 NPK / DLL / OTHER(dstr.txt) 到游戏目录；携带的 DLL 会并入 GameGaurd.ini\n\n'
      + '注意：游戏客户端（DNF.exe）必须已退出；服务端若正在运行，随后会询问是否重启以生效。\n\n继续？',
      '生成运行方案');
    if (r.value !== 'yes') return;
    await withBusy(async () => {
      let res;
      try { res = await call('mod.build', {}); }
      catch (e) { res = { ok: false, error: String(e.message || e) }; }
      if (!res || res.ok === false) {
        toast('error', (res && res.error) || '应用失败');
        say('error', '>>> [MOD] 应用失败：' + ((res && res.error) || ''));
        return;
      }
      const skipped = (res.skipped || []).length;
      toast('success', 'MOD 运行方案已生成' + (skipped ? `（跳过 ${skipped} 个）` : ''));
      say('success', '>>> [MOD] 运行方案已生成，应用 ' + (res.applied || 0) + ' 个子项');
      for (const s of (res.skipped || [])) say('warning', '>>> [MOD] 跳过 ' + s.id + '：' + s.reason);
      await refresh(false);
      if (res.serverRunning) {
        const rr = await confirmModal('服务端正在运行',
          '检测到服务端正在运行。\n\n是否立即重启服务端以应用本次 MOD？（不重启则下次启动服务端时自动生效）',
          '立即重启服务端');
        if (rr.value === 'yes') {
          try { await call('server.restart', {}); toast('success', '已重启服务端'); }
          catch (e) { toast('error', '重启服务端失败：' + String(e.message || e)); }
        }
      } else {
        toast('info', '已生成运行方案，请启动服务端后生效');
      }
    });
  }

  async function doClear() {
    const r = await confirmModal('清除 MOD',
      '将清除 MOD 运行方案并恢复原始资源（客户端 Script.pvf / dstr.txt 从备份还原，删除复制进来的 NPK/DLL）。\n\n游戏客户端必须已退出。继续？',
      '清除并还原');
    if (r.value !== 'yes') return;
    await withBusy(async () => {
      let res;
      try { res = await call('mod.clear', {}); }
      catch (e) { res = { ok: false, error: String(e.message || e) }; }
      if (!res || res.ok === false) { toast('error', (res && res.error) || '清除失败'); return; }
      toast('success', res.cleared ? 'MOD 已清除并恢复原始资源' : (res.message || '没有已应用的 MOD'));
      say('secondary', '>>> [MOD] ' + (res.message || '已清除'));
      await refresh(false);
      if (res.serverRunning) {
        const rr = await confirmModal('服务端正在运行', '是否重启服务端以应用清除结果？', '立即重启服务端');
        if (rr.value === 'yes') { try { await call('server.restart', {}); } catch { } }
      }
    });
  }

  async function doImport() {
    const pick = await openFileBrowser({
      mode: 'open', title: '选择 MOD 合集 ZIP', filter: 'zip',
      startPath: (ctx.paths && (ctx.paths.gr || ctx.paths.ad)) || '', okText: '导入此合集',
    });
    if (pick.value !== 'ok') return;
    if (!/\.zip$/i.test(pick.path || '')) { toast('warning', 'MOD 必须是 .zip 压缩包'); return; }
    await withBusy(async () => {
      let res;
      try { res = await call('mod.import', { path: pick.path }); }
      catch (e) { res = { ok: false, error: String(e.message || e) }; }
      if (res && res.ok) { toast('success', '已导入合集：' + (pick.fileName || '')); if (res.state) { state = res.state; render(); } else await refresh(false); }
      else toast('error', (res && res.error) || '导入失败');
    });
  }

  async function withBusy(fn) {
    if (busy) return;
    busy = true;
    wrap.classList.add('busy');
    try { await fn(); } finally { busy = false; wrap.classList.remove('busy'); }
  }

  async function refresh(fromUser) {
    try {
      const res = await call('mod.state', {});
      if (!res || res.ok === false) { setStatus('读取 MOD 失败：' + ((res && res.error) || '未知错误')); return; }
      state = res;
      render();
    } catch (e) {
      if (fromUser) toast('error', '读取 MOD 失败：' + String(e.message || e));
      setStatus('读取 MOD 失败：' + String(e.message || e));
    }
  }

  // ---------------- 初始化 ----------------
  activeTab = 'mod';
  dllRendered = false;
  switchTab('mod');
  refresh(false);
  pageEl.appendChild(wrap);

  mounted = { alive: () => wrap.isConnected, refresh: () => { if (activeTab === 'mod') refresh(false); else refreshDllIfActive(); } };
  return null;
}

export function refreshModIfActive() {
  if (!mounted || !mounted.alive()) { mounted = null; return false; }
  mounted.refresh();
  return true;
}
