import test from 'node:test';
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { mirror } from '../Packaging/Mirror.mjs';

const gh = 'https://api.github.com/repos/yyckn/douyin-desktop/releases';
const cnb = 'https://api.cnb.cool/yyckn/douyin-desktop/-/releases';
const microsoft = 'https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json';
const hash = (type, bytes) => createHash(type).update(bytes).digest('hex');
const runtime = (arch, patch=16) => 'dotnet-runtime-10.0.' + patch + '-win-' + arch + '.exe';
const x64 = runtime('x64'), arm = runtime('arm64');

// Run the production request/publish code with an in-memory release and no network.
function fixture(t, tag='dotnet-10') {
    // Fixture events must not produce publication logs or GitHub warning annotations.
    t.mock.method(console,'log',()=>{});
    t.mock.method(console,'warn',()=>{});
    const original = process.env.CNB_RELEASE_TOKEN;
    process.env.CNB_RELEASE_TOKEN = 'offline';
    t.after(() => {
        if (original === undefined) delete process.env.CNB_RELEASE_TOKEN;
        else process.env.CNB_RELEASE_TOKEN = original;
    });

    const source = {tag_name:tag, draft:false, prerelease:false, assets:[]};
    const downloads = new Map(), uploads = new Map(), calls = [], writes = [];
    const dest = {id:7, draft:false, assets:[]};
    const metadata = {'channel-version':'10.0', releases:[
        {'release-version':'10.0.16',runtime:{version:'10.0.16',files:[]}}
    ]};
    function attach(name, data=Buffer.from(name)) {
        const url = 'https://github.com/yyckn/douyin-desktop/releases/download/'+tag+'/'+name;
        const info = {name,size:data.length,browser_download_url:url,digest:'sha256:'+hash('sha256',data)};
        source.assets.push(info);
        downloads.set(url, data);
        return info;
    }
    if (tag === 'dotnet-10') {
        for (const arch of ['x64','arm64']) {
            const name = runtime(arch);
            attach(name);
            metadata.releases[0].runtime.files.push({
                rid:'win-'+arch,name:'dotnet-runtime-win-'+arch+'.exe',
                url:'https://builds.dotnet.microsoft.com/dotnet/Runtime/10.0.16/'+name,
                hash:hash('sha512',name)
            });
        }
    }

    t.mock.method(globalThis,'fetch',async (url, options) => {
        const method = options.method || 'GET';
        calls.push(url);
        if (url === gh+'/tags/'+tag) return Response.json(source);
        if (url === gh+'?per_page=100') return Response.json([{tag_name:'dotnet-10',prerelease:false}, source]);
        if (url === microsoft) {
            assert.equal(options.headers?.Authorization,undefined);
            return Response.json(metadata);
        }
        if (downloads.has(url)) return new Response(downloads.get(url));
        if (url.startsWith('https://upload.invalid/')) {
            assert.equal(method,'PUT');
            assert.equal(options.headers?.Authorization,undefined);
            uploads.set(url.split('/').at(-1),options.body);
            return new Response(null);
        }
        assert.equal(options.headers.Authorization,'Bearer offline');
        if (url === cnb+'/tags/'+tag) return dest.assets.length ? Response.json(dest) : new Response(null,{status:404});
        const body = options.body && JSON.parse(options.body);
        writes.push({url,method,body});
        if (url === cnb && method === 'POST') return Response.json({...dest, draft:true});
        if (url === cnb+'/7/asset-upload-url') return Response.json({
            upload_url:'https://upload.invalid/'+body.asset_name,
            verify_url:cnb+'/7/asset-upload-confirmation/'+body.asset_name
        });
        if (url.startsWith(cnb+'/7/asset-upload-confirmation/') || (url === cnb+'/7' && method === 'PATCH'))
            return new Response(null,{status:204});
        throw Error('unexpected request '+url);
    });

    return {source,attach,dest,metadata,downloads,uploads,calls,writes};
}

test('dotnet-10 publishes only the highest Windows Runtime pair, never latest or app channels', async t => {
    const f=fixture(t);
    for (const name of [runtime('x64',9),runtime('arm64',9),runtime('x86',9),
        'dotnet-sdk-10.0.405-win-x64.exe','update.json','unrelated.exe']) f.attach(name);
    await mirror('dotnet-10');
    assert.deepEqual([...f.uploads.keys()],[x64,arm,'SHA256SUMS.txt']);
    assert.equal(f.uploads.get('SHA256SUMS.txt').toString(),[x64,arm].map(n=>hash('sha256',n)+'  '+n+'\n').join(''));
    const create=f.writes[0].body, publish=f.writes.at(-1).body;
    assert.equal(create.tag_name,'dotnet-10');
    assert.equal(create.draft,true);
    assert.equal(publish.draft,false);
    for (const meta of [create,publish]) {
        assert.equal(meta.prerelease,true);
        assert.equal(meta.make_latest,'false');
    }
    assert(!f.calls.some(url=>url.includes('/updates') || url.includes('per_page=')));
    assert.equal(f.calls.filter(url=>url.includes('asset-upload-confirmation/')).length,3);
});

test('optional matching x86 runtime is verified and mirrored alongside the existing pair',async t=>{
    const f=fixture(t);
    const name=runtime('x86');
    f.attach(name);
    f.metadata.releases[0].runtime.files.push({
        rid:'win-x86',name:'dotnet-runtime-win-x86.exe',
        url:'https://builds.dotnet.microsoft.com/dotnet/Runtime/10.0.16/'+name,
        hash:hash('sha512',name)
    });
    await mirror('dotnet-10');
    assert.deepEqual([...f.uploads.keys()],[x64,arm,name,'SHA256SUMS.txt']);
    assert(!f.calls.some(url=>url.includes('/updates')));
});

test('verify-only works without CNB credentials or requests', async t => {
    const f=fixture(t);
    delete process.env.CNB_RELEASE_TOKEN;
    await mirror('dotnet-10',{verifyOnly:true});
    assert(f.calls.includes(microsoft));
    assert(!f.calls.some(url=>url.startsWith(cnb)));
});

for (const [reason,change,expected] of [
    ['SDK only',f=>{f.source.assets=[];f.attach('dotnet-sdk-10.0.405-win-x64.exe')}, /not the SDK/],
    ['incomplete new patch',f=>f.attach(runtime('x64',17)), /10\.0\.17-win-arm64/],
    ['GitHub digest mismatch',f=>{f.source.assets[1].digest='bad'}, /GitHub SHA-256 mismatch/],
    ['wrong Microsoft channel',f=>{f.metadata['channel-version']='11.0'}, /channel/],
    ['unknown patch',f=>{f.metadata.releases=[]}, /Unknown Microsoft/],
    ['ARM64 binary changed after x64 passed',f=>{f.source.assets.pop();f.attach(arm,Buffer.from('wrong'))}, /Microsoft SHA-512 mismatch/],
    ['missing ARM64 hash',f=>{f.metadata.releases[0].runtime.files.pop()}, /Missing Microsoft SHA-512/],
    ['missing x86 hash',f=>f.attach(runtime('x86')), /Missing Microsoft SHA-512/],
    ['oversized file',f=>{f.source.assets[0].size=129*1024*1024}, /oversized/],
    ['draft release',f=>{f.source.draft=true}, /published GitHub release/]
]) test('rejects '+reason+' before any CNB requests',async t=>{
    const f=fixture(t);
    change(f);
    await assert.rejects(mirror('dotnet-10'),expected);
    assert(!f.calls.some(url=>url.startsWith(cnb)));
});

test('an identical published pair is reused; changing an existing EXE is refused',async t=>{
    const f=fixture(t);
    const url='https://cnb.cool/yyckn/douyin-desktop/-/releases/download/dotnet-10/';
    for (const name of [x64,arm]) {
        f.dest.assets.push({name});
        f.downloads.set(url+name,Buffer.from(name));
    }
    await mirror('dotnet-10');
    assert.deepEqual([...f.uploads.keys()],['SHA256SUMS.txt']);
    f.downloads.set(url+x64,Buffer.from('changed'));
    f.writes.length=0;
    await assert.rejects(mirror('dotnet-10'),/Refusing to replace/);
    assert.equal(f.writes.length,0);
});

test('a newer runtime release does not displace the latest app release',async t=>{
    const f=fixture(t,'1.2.0');
    f.attach('Douyin_Desktop-Setup-v1.2.0-x64.exe');
    f.attach(x64);
    await mirror('1.2.0');
    assert.equal(f.writes.at(-1).body.make_latest,'true');
    assert.deepEqual([...f.uploads.keys()],['Douyin_Desktop-Setup-v1.2.0-x64.exe','SHA256SUMS.txt']);
    assert(!f.calls.includes(microsoft));
});

test('an x86 app installer and its signed manifest must be uploaded together',async t=>{
    const f=fixture(t,'1.6.0');
    f.attach('Douyin_Desktop-Setup-v1.6.0-x86.exe');
    await assert.rejects(mirror('1.6.0'),/Missing signed update-x86.json/);
    f.source.assets=[];
    f.attach('update-1.6.0-x86.json');
    await assert.rejects(mirror('1.6.0'),/Missing or oversized .*x86.exe/);
    assert(!f.calls.some(url=>url.startsWith(cnb)));
});

test('app manifests remain mandatory and unknown tags fail closed',async t=>{
    const f=fixture(t,'1.8.0');
    f.attach('Douyin_Desktop-Setup-v1.8.0-x64.exe');
    await assert.rejects(mirror('dotnet-11'),/Invalid release tag/);
    await assert.rejects(mirror('1.8.0'),/Missing signed update.json/);
    assert(!f.calls.some(url=>url.startsWith(cnb)));
});
