// node InazumaSearchUnitTest/search-ui.test.js
const assert = require('node:assert/strict');
const vm = require('node:vm');
const source = require('node:fs').readFileSync(__dirname + '/../InazumaSearch/html/inazuma.js', 'utf8');
const calls = [];
const labels = [];
const ui = {
    performance, $: id => {
        const element = new Proxy({}, { get: (target, method) => {
            if (method in target) return target[method];
            return (key, value) => {
                if (method === 'text') {
                    if (id === '#DRILLDOWN-RESULT-FOLDER-LABEL') labels.length = 0;
                    target.caption = key;
                }
                if (method === 'attr') target[key] = value;
                if (method === 'append' && id === '#DRILLDOWN-RESULT-FOLDER-LABEL') labels.push(key);
                return element;
            };
        }});
        return element;
    },
    api: { getUserSettings: () => '{"DisplayPageSizeForListView":10}' },
    asyncApi: { search: (...args) => new Promise(resolve => calls.push({args, resolve})) }
};
vm.runInNewContext(source.slice(0, source.indexOf('function addFolderToCrawlModal')), ui);
ui.displayResultRows = () => {};
const tick = () => new Promise(resolve => setImmediate(resolve));
const result = JSON.stringify({ orderList: [], pageSize: 10, nHits: 30, formatDrilldownLinks: [], folderLabelDrilldownLinks: [] });

(async () => {
    ui.displayNextPageResultsIfExists();
    ui.executeSearch(null);
    ui.folderDrilldown('example');
    assert.equal(calls.length, 0);
    ui.executeSearch({keyword: 'one'}, true, 'txt', 'label', 'date', 'list');
    ui.displayNextPageResultsIfExists();
    assert.equal(calls.length, 1);
    calls[0].resolve(result);
    await tick();
    ui.displayNextPageResultsIfExists();
    ui.displayNextPageResultsIfExists();
    assert.equal(calls.length, 2);
    assert.deepEqual(calls[1].args.slice(1), [false, 10, 'txt', 'label', 'date', 'list']);
    ui.executeSearch({keyword: 'two'});
    calls[2].resolve(result);
    calls[1].resolve(null);
    await tick();
    assert.equal(ui.g_searchFinished, false);
    ui.displayNextPageResultsIfExists();
    calls[3].resolve(null);
    await tick();
    assert.equal(ui.g_searchFinished, true);
    assert.equal(ui.g_lastSearchOffset, 0);
    ui.executeSearch({keyword: 'three'});
    calls[4].resolve(null);
    await tick();
    assert.equal(ui.g_searched, false);
    assert.equal(ui.g_searchFinished, true);
    ui.executeSearch({keyword: 'four'}, true, null, 'A&B');
    calls[5].resolve(JSON.stringify({ ...JSON.parse(result), folderLabelDrilldownLinks: [{folderLabel: 'A&B'}] }));
    await tick();
    assert.equal(labels[0].caption, '[A&B]');
    assert.equal(labels[1].caption, '解除');
    const names = ['企画 "春"', 'A&B', '資料<控え>'];
    ui.executeSearch({keyword: 'five'});
    calls[6].resolve(JSON.stringify({ ...JSON.parse(result),
        folderLabelDrilldownLinks: names.map(folderLabel => ({folderLabel, nSubRecs: 2})) }));
    await tick();
    assert.deepEqual(labels.map(link => link['data-value']), names);
    assert.deepEqual(labels.map(link => link.caption), names.map(name => name + '(2)'));
})();
