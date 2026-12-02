import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const source = readFileSync(new URL('../app/wwwroot/recovery-settings.js', import.meta.url), 'utf8');
const html = readFileSync(new URL('../app/wwwroot/index.html', import.meta.url), 'utf8');
assert.match(html, /id="open-recovery" class="secondary admin-only" hidden/);
assert.match(html, /recovery-settings\.js/);
function fixture(armed, reject = false) {
    const elements = new Map(), requests = [], notices = [];
    const $ = id => {
        if (!elements.has(id)) elements.set(id, {
            value: '', disabled: false, hidden: false, open: false,
            addEventListener(event, callback) { this[event] = callback; },
            showModal() { this.open = true; }, close() { this.open = false; }
        });
        return elements.get(id);
    };
    const mappings = Array.from({length: 15}, (_,i) => ({
        id: String(i), name: i === 0 ? 'East <unsafe>' : 'West ' + i,
        source: 'source ' + i, destination: 'destination ' + i, enabled: true, selected: false
    }));
    vm.runInNewContext(source, {
        $, esc: value => String(value).replaceAll('<','&lt;').replaceAll('>','&gt;'),
        busy: (_, action) => action(), notice: (...args) => notices.push(args),
        api: async (path, method, body) => {
            requests.push({path,method,body});
            if(reject && method === 'PUT') throw new Error('Mapping settings changed');
            return {armed,revision:'revision',mappings};
        }
    });
    return {$,requests,notices};
}
const normal=fixture(false);
await normal.$('open-recovery').click();
assert(normal.$('recovery-dialog').open);
assert(normal.$('recovery-options').innerHTML.includes('East &lt;unsafe&gt;'));
normal.$('recovery-filter').value='West';
normal.$('recovery-filter').input();
normal.$('recovery-select-shown').click();
assert.equal(normal.$('recovery-count').textContent,'14 selected');
normal.$('recovery-filter').value='East';
normal.$('recovery-filter').input();
normal.$('recovery-select-shown').click();
assert.equal(normal.$('recovery-count').textContent,'15 selected');
await normal.$('recovery-form').submit({preventDefault(){}});
assert.equal(normal.requests.filter(r=>r.method==='PUT').length,1);
assert.equal(normal.requests[1].body.mappingIds.length,15);
assert.equal(normal.requests[1].body.revision,'revision');
assert(!normal.$('recovery-dialog').open);
assert.match(normal.notices[0][0],/still paused/);
const locked=fixture(true);
await locked.$('open-recovery').click();
assert(locked.$('save-recovery').disabled);
assert(locked.$('recovery-select-shown').disabled);
await locked.$('recovery-form').submit({preventDefault(){}});
assert.equal(locked.requests.length,1);
const stale=fixture(false,true);
await stale.$('open-recovery').click();
await stale.$('recovery-form').submit({preventDefault(){}});
assert(stale.$('recovery-dialog').open);
assert.equal(stale.$('recovery-error').textContent,'Mapping settings changed');
console.log('PASS recovery dialog filtering, bulk save, pause and stale-response guards');
