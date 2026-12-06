// Quest Atlas — the web's text subset of quest editing (MSUIClient shared_docs/QUEST_TABLETOP.md §13, slice 6).
// The client's Quest Tabletop is the complete editor; here the long text is written: Story, Objectives, Progress and
// Completion. It writes the SAME World Pack documents the client does (POST /WorldPacks/Content):
//   * a pack quest (id >= 7,000,000): its own dbrow:quest_template doc, text fields changed, everything else kept;
//   * a Blizzard quest: the pack's "quest-override" doc (one pack per quest) or, the first time, a new override built
//     from the stock row (GET /QuestAtlas/StockQuest) - same quest id, the stock row untouched underneath.
// Text cannot strand a quest, so no guardrail blocks it; the change reaches players at the next publish.

const PACK_BASE = 7000000;
const FIELDS = [
    { col: 'Details', label: 'Story (what the giver says)', from: q => q.text.details, rows: 7 },
    { col: 'Objectives', label: 'Objectives', from: q => q.text.objectives, rows: 3 },
    { col: 'RequestItemsText', label: 'Progress (while incomplete)', from: q => q.text.requestItems, rows: 3 },
    { col: 'OfferRewardText', label: 'Completion (on turn-in)', from: q => q.text.offerReward, rows: 5 },
];
const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

async function getJson(url) {
    const r = await fetch(url);
    if (!r.ok) throw new Error(`${url}: HTTP ${r.status}`);
    return r.json();
}

/** Where a quest's text lives today: { mode: 'pack'|'override'|'new-override'|'locked', packId, body, note }. */
async function locate(q) {
    if (q.id >= PACK_BASE) {
        const d = await getJson('/WorldPacks/Docs?kind=dbrow:quest_template');
        const doc = (d.docs ?? []).find(x => +x.body?.entry === q.id);
        return doc ? { mode: 'pack', packId: doc.packId, body: doc.body }
            : { mode: 'locked', note: 'This quest is not stored in any pack on this web app.' };
    }
    const d = await getJson('/WorldPacks/Docs?kind=quest-override');
    const doc = (d.docs ?? []).find(x => x.docKey === String(q.id));
    if (doc) return { mode: 'override', packId: doc.packId, body: doc.body };
    const s = await getJson(`/QuestAtlas/StockQuest?entry=${q.id}`);
    if (!s.success) return { mode: 'locked', note: s.error };
    if (!s.quest.overridePossible)
        return { mode: 'locked', note: `This quest already has a stock row at patch ${s.quest.overridePatch}: a pack cannot replace it without editing Blizzard data in place (owner sign-off).` };
    const body = { ...s.quest.row };
    delete body.patch;
    return { mode: 'new-override', packId: 0, body };
}

/** Render the editor into `host` for quest `q`; `onSaved(text)` gets the new texts keyed like q.text. */
export async function openTextEditor(host, q, onSaved) {
    host.innerHTML = '<div class="qa-empty">Finding where this quest is stored…</div>';
    let where, packs;
    try {
        [where, packs] = await Promise.all([locate(q), getJson('/WorldPacks/Packs').then(p => p.packs ?? [])]);
    } catch (e) {
        host.innerHTML = `<div class="qa-badge warn">Cannot edit here: ${esc(e.message)}</div>`;
        return;
    }
    if (where.mode === 'locked') { host.innerHTML = `<div class="qa-empty">${esc(where.note)}</div>`; return; }
    const owner = packs.find(p => p.id === where.packId);
    const packPick = where.mode === 'new-override'
        ? `<label class="qa-edit-label">Pack that will own your version
             <select id="qaEditPack">${packs.map(p => `<option value="${p.id}">${esc(p.name)}${p.enabled ? '' : ' (draft only)'}</option>`).join('')}</select></label>`
        : `<div class="qa-obj-sub">Stored in pack <b>${esc(owner?.name ?? where.packId)}</b>${where.mode === 'override' ? ' (your version of this Blizzard quest)' : ''}.</div>`;
    const kind = where.mode === 'pack' ? 'Your quest' : 'Blizzard quest: saving stores your version under the same quest id; the original stays underneath.';
    host.innerHTML = `
        <div class="qa-section">Edit text</div>
        <div class="qa-obj-sub">${esc(kind)} Places, people, objectives, chains and rewards are edited on the client's Quest Tabletop.</div>
        ${packPick}
        ${FIELDS.map(f => `<label class="qa-edit-label">${f.label}
            <textarea class="qa-edit-text" data-col="${f.col}" rows="${f.rows}">${esc(where.body[f.col] ?? f.from(q) ?? '')}</textarea></label>`).join('')}
        <div class="qa-obj-sub">$N name · $C class · $R race · $B new line · $G male:female;</div>
        <div class="qa-edit-actions"><button class="qa-btn" id="qaEditSave">Save text</button> <button class="qa-btn ghost" id="qaEditCancel">Cancel</button>
        <span id="qaEditStatus" class="qa-obj-sub"></span></div>`;
    host.querySelector('#qaEditCancel').addEventListener('click', () => { host.innerHTML = ''; });
    host.querySelector('#qaEditSave').addEventListener('click', async () => {
        const status = host.querySelector('#qaEditStatus');
        const body = { ...where.body };
        host.querySelectorAll('.qa-edit-text').forEach(t => { body[t.dataset.col] = t.value; });
        const packId = where.mode === 'new-override' ? +host.querySelector('#qaEditPack').value : where.packId;
        const item = where.mode === 'pack'
            ? { kind: 'dbrow:quest_template', body }
            : { kind: 'quest-override', key: String(q.id), body: { ...body, entry: q.id } };
        status.textContent = 'Saving…';
        try {
            const r = await fetch('/WorldPacks/Content', {
                method: 'POST', headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ packId, label: `quest text ${q.id} (web)`, operator: 'web Quest Atlas', items: [item] }),
            });
            const j = await r.json();
            if (!r.ok || !j.success) throw new Error(j.error ?? `HTTP ${r.status}`);
            status.textContent = 'Saved to the pack. Players read it after the next publish.';
            where = { mode: where.mode === 'new-override' ? 'override' : where.mode, packId, body };
            onSaved?.({ details: body.Details, objectives: body.Objectives, requestItems: body.RequestItemsText, offerReward: body.OfferRewardText });
        } catch (e) {
            status.textContent = 'Not saved: ' + e.message;
        }
    });
}
