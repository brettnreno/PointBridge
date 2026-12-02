'use strict';
let recoverySettings, recoverySelected = new Set();
const recoveryShown = () => {
    const query = $('recovery-filter').value.trim().toLowerCase();
    return recoverySettings.mappings.filter(row =>
        [row.name, row.source, row.destination].some(value => value.toLowerCase().includes(query)));
};
function renderRecoveryOptions() {
    const shown = recoveryShown();
    const locked = recoverySettings.armed;
    $('recovery-paused').hidden = !locked;
    $('recovery-select-shown').disabled = locked || shown.length === 0;
    $('recovery-clear-shown').disabled = locked || shown.length === 0;
    $('save-recovery').disabled = locked;
    $('recovery-count').textContent = recoverySelected.size + ' selected';
    $('recovery-options').innerHTML = shown.length ? shown.map(row =>
        `<label class="check-label recovery-choice"><input type="checkbox" value="${esc(row.id)}" ${recoverySelected.has(row.id)?'checked':''} ${locked?'disabled':''}><span><strong>${esc(row.name || 'Untitled mapping')}</strong>${row.enabled?'':' (mapping disabled)'}<small>${esc(row.source)} → ${esc(row.destination)}</small></span></label>`
    ).join('') : '<p class="muted">No matching direct Metasys mappings.</p>';
}
$('open-recovery').addEventListener('click', () => busy($('open-recovery'), async () => {
    recoverySettings = await api('/api/recovery-settings');
    recoverySelected = new Set(recoverySettings.mappings.filter(row => row.selected).map(row => row.id));
    $('recovery-error').hidden = true;
    $('recovery-filter').value = '';
    renderRecoveryOptions();
    $('recovery-dialog').showModal();
}));
$('recovery-filter').addEventListener('input', renderRecoveryOptions);
$('recovery-options').addEventListener('change', event => {
    const input = event.target.closest('input[type=checkbox]');
    if (!input || recoverySettings.armed) return;
    if (input.checked) recoverySelected.add(input.value); else recoverySelected.delete(input.value);
    $('recovery-count').textContent = recoverySelected.size + ' selected';
});
for (const [button, select] of [['recovery-select-shown', true], ['recovery-clear-shown', false]]) {
    $(button).addEventListener('click', () => {
        if (recoverySettings.armed) return;
        for (const {id} of recoveryShown()) {
            if (select) recoverySelected.add(id); else recoverySelected.delete(id);
        }
        renderRecoveryOptions();
    });
}
for (const button of ['cancel-recovery', 'close-recovery']) $(button).addEventListener('click', () => $('recovery-dialog').close());
$('recovery-form').addEventListener('submit', async event => {
    event.preventDefault();
    if (recoverySettings.armed || $('save-recovery').disabled) return;
    $('save-recovery').disabled = true;
    $('recovery-error').hidden = true;
    try {
        await api('/api/recovery-settings', 'PUT', {mappingIds: [...recoverySelected], revision: recoverySettings.revision});
        $('recovery-dialog').close();
        notice('Recovery settings saved. Transfers are still paused.', true);
    } catch (error) {
        $('recovery-error').textContent = error.message;
        $('recovery-error').hidden = false;
    } finally { $('save-recovery').disabled = false; }
});
