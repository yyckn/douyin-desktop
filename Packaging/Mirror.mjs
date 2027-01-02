import { createHash, verify } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';
import assert from 'node:assert/strict';
import { setTimeout as delay } from 'node:timers/promises';

const repo = 'yyckn/douyin-desktop';
const gh = 'https://api.github.com/repos/' + repo + '/releases';
const cnb = 'https://api.cnb.cool/' + repo + '/-/releases';
const download = (tag, name) => 'https://cnb.cool/'+repo+'/-/releases/download/'+tag+'/'+name;
const runtimeTag = 'dotnet-10';
const runtimeIndex = 'https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json';
const appTag = /^v?(\d+\.\d+\.\d+)(?:[-+][a-zA-Z0-9._-]+)?$/;
const architectures = ['x64','arm64','x86'];
const sha = data => createHash('sha256').update(data).digest('hex');

async function request(url, options = {}, optional = false) {
    let response;
    try {
        response = await fetch(url, {redirect:'error', signal:AbortSignal.timeout(180000), ...options});
    } catch (err) {
        const code = err.cause?.code || err.name;
        // Never log the signed upload URL.
        const error = new Error((options.method || 'GET') + ' ' + new URL(url).host + ' failed: ' + code);
        error.retryable = ['TimeoutError','ECONNRESET','ETIMEDOUT','EPIPE','EAI_AGAIN','UND_ERR_SOCKET',
            'UND_ERR_CONNECT_TIMEOUT','UND_ERR_HEADERS_TIMEOUT','UND_ERR_BODY_TIMEOUT'].includes(code);
        throw error;
    }
    if (optional && response.status === 404) return null;
    if (!response.ok) {
        const code = (await response.json().catch(()=>({})))?.errcode;
        const error = new Error((options.method || 'GET') + ' ' + new URL(url).host + ' HTTP ' + response.status +
            (Number.isInteger(code) ? ' API code ' + code : ''));
        error.retryable = [408,429,500,502,503,504].includes(response.status);
        throw error;
    }
    return response;
}

async function api(base, path, method='GET', data, optional=false) {
    const token = base === gh ? process.env.GH_TOKEN : process.env.CNB_RELEASE_TOKEN;
    const headers = {Accept:base === gh ? 'application/vnd.github+json' : 'application/vnd.cnb.api+json',
        'User-Agent':'douyin-desktop-release-mirror'};
    if (data) headers['Content-Type']='application/json';
    if (token) headers.Authorization = 'Bearer ' + token;
    const response = await request(base + path, {method, headers, body:JSON.stringify(data)}, optional);
    if (!response || response.status === 204) return null;
    const text = await response.text();
    return text ? JSON.parse(text) : null;
}

async function asset(source, name, limit) {
    const info = source.assets.find(a => a.name === name);
    assert(info && info.size > 0 && info.size <= limit, 'Missing or oversized ' + name);
    assert.equal(info.browser_download_url, 'https://github.com/' + repo + '/releases/download/' + source.tag_name + '/' + name);
    const response = await request(info.browser_download_url, {redirect:'follow'});
    const bytes = Buffer.from(await response.arrayBuffer());
    assert.equal(bytes.length, info.size, 'Incomplete download: ' + name);
    const digest = sha(bytes);
    assert.equal('sha256:' + digest, info.digest, 'GitHub SHA-256 mismatch for ' + name);
    return {bytes,digest};
}

async function appAssets(source, version) {
    const tag = source.tag_name;
    const [major,minor] = version.split('.').map(Number);
    const requireBoth = major > 1 || (major === 1 && minor >= 7);
    const installerName = arch => 'Douyin_Desktop-Setup-v' + version + '-' + arch + '.exe';
    const files = {};
    const channels = {};
    for (const arch of architectures) {
        const installer = installerName(arch);
        const suffix = arch === 'x64' ? '' : '-' + arch;
        const canonical = 'update' + suffix + '.json';
        // The installer produces update.json. Versioned copies are also valid attachments.
        const manifest = [canonical, 'update-' + version + suffix + '.json'].find(name =>
            source.assets.some(a => a.name === name));
        // Historical releases may have no x86 assets. Never publish half a pair.
        const hasInstaller = source.assets.some(a => a.name === installer);
        if (arch === 'x86' && !hasInstaller && !manifest) continue;
        if (arch !== 'x86' && !requireBoth && !hasInstaller) continue;
        const {bytes,digest} = await asset(source, installer, 512*1024*1024);
        const signed = arch === 'x64' && tag === '1.3.0' ? readFileSync('Packaging/update-1.3.0.json') :
            manifest ? (await asset(source, manifest, 8192)).bytes : null;
        if (requireBoth || arch === 'x86') assert(signed, 'Missing signed ' + canonical);
        if (signed) {
            const envelope = JSON.parse(signed);
            const payload = Buffer.from(envelope.payload, 'base64');
            const key = Buffer.from(readFileSync('App/UpdateKey.txt','utf8').trim(), 'base64');
            assert(verify('sha256',payload,{key,format:'der',type:'spki',dsaEncoding:'ieee-p1363'},
                Buffer.from(envelope.signature,'base64')), 'Invalid update signature');
            assert.deepEqual(JSON.parse(payload), {tag,preview:source.prerelease,name:installer,size:bytes.length,sha256:digest});
            console.log('Verified signed manifest', arch === 'x64' && tag === '1.3.0' ? 'Packaging/update-1.3.0.json' : manifest);
        }
        console.log('Verified', installer, digest);
        files[installer] = bytes;
        if (signed) {
            files[canonical] = signed;
            channels[(source.prerelease ? 'preview' : 'stable') + suffix + '.json'] = signed;
        } else console.warn('::warning::No signed ' + canonical + '; channel unchanged.');
    }
    return {files,channels};
}

// A dependency release has no app manifest and must never write an update channel.
// Only mirror the newest stable patch in the release. Do not silently fall back
// to an older patch while the required installers are still uploading.
async function runtimeAssets(source) {
    const pattern = /^dotnet-runtime-10\.0\.(0|[1-9]\d{0,5})-win-(x64|arm64|x86)\.exe$/;
    const patches = source.assets.map(a => pattern.exec(a.name)).filter(Boolean).map(m => Number(m[1]));
    assert(patches.length, 'dotnet-10 requires dotnet-runtime-10.0.N-win-{x64,arm64}.exe, not the SDK');
    const version = '10.0.' + Math.max(...patches);
    const filename = arch => 'dotnet-runtime-' + version + '-win-' + arch + '.exe';
    const targets = architectures.filter(arch => arch !== 'x86' || source.assets.some(a => a.name === filename(arch)));
    const names = targets.map(filename);
    for (const name of names) {
        assert(source.assets.filter(a => a.name === name).length === 1, 'Expected exactly one ' + name);
    }

    const response = await request(runtimeIndex);
    const metadata = await response.json();
    assert.equal(metadata['channel-version'], '10.0', 'Unexpected Microsoft release channel');
    const runtime = metadata.releases.find(r => r['release-version'] === version)?.runtime;
    assert(runtime?.version === version, 'Unknown Microsoft .NET Runtime ' + version);

    const files = {};
    for (const [i,name] of names.entries()) {
        const rid = 'win-' + targets[i];
        const official = runtime.files.find(f => f.rid === rid && f.name === 'dotnet-runtime-' + rid + '.exe');
        assert(official?.url?.endsWith('/' + name) && /^[0-9a-f]{128}$/i.test(official.hash),
            'Missing Microsoft SHA-512 for ' + name);
        const {bytes} = await asset(source, name, 128*1024*1024);
        assert.equal(createHash('sha512').update(bytes).digest('hex'), official.hash.toLowerCase(),
            'Microsoft SHA-512 mismatch for ' + name);
        files[name] = bytes;
        console.log('Verified Microsoft .NET Runtime', name);
    }
    return {files,channels:{}};
}

async function upload(id, name, data, overwrite=false) {
    console.log('Uploading', name);
    const path = '/' + id + '/asset-upload-';
    for (let attempt=1; ; attempt++) {
        // Get a fresh URL for each transfer. Confirm only the successful attempt.
        const {upload_url,verify_url} = await api(cnb, path+'url','POST',
            {asset_name:name, size:data.length, overwrite, ttl:0});
        const confirm = new URL(verify_url, cnb + '/').href;
        assert(confirm.startsWith(cnb + path + 'confirmation/'), 'Unexpected CNB confirmation endpoint');
        assert(new URL(upload_url).protocol === 'https:');
        try {
            const timeoutMs = name.endsWith('.exe') ? 480_000 : 180_000;
            await request(upload_url, {method:'PUT', body:data, signal:AbortSignal.timeout(timeoutMs)});
        } catch (error) {
            if (!error.retryable || attempt >= 3) throw error;
            console.warn(`::warning::${name} upload attempt ${attempt} failed: ${error.message}. Retrying.`);
            await delay(10_000 * attempt);
            continue;
        }
        await api(cnb, confirm.slice(cnb.length), 'POST');
        return;
    }
}

async function publish(tagName, name, body, preview, files, latest=false) {
    const meta = {name,body,prerelease:preview,make_latest:latest?'true':'false'};
    const existing = await api(cnb, '/tags/'+tagName, 'GET', undefined, true);
    const release = existing || await api(cnb, '', 'POST',
        {...meta,make_latest:'false',draft:true,tag_name:tagName,target_commitish:'main'});
    assert(release?.id);
    for (const [filename, data] of Object.entries(files)) {
        const old = release.assets?.find(a => a.name === filename);
        if (old && filename.endsWith('.exe') && !release.draft) {
            // Verify previously published bytes via the public download link before reusing.
            const publicFile = await request(download(tagName,filename),{redirect:'follow'});
            assert.equal(sha(Buffer.from(await publicFile.arrayBuffer())), sha(data), 'Refusing to replace installer');
            continue;
        }
        await upload(release.id,filename,data,!!old);
    }
    await api(cnb, '/'+release.id,'PATCH',{...meta,draft:false});
    console.log('Published', tagName);
}

export async function mirror(tag, {verifyOnly=false}={}) {
    const isRuntime = tag === runtimeTag;
    const version = appTag.exec(tag)?.[1];
    assert(isRuntime || version, 'Invalid release tag');

    const source = await api(gh, '/tags/' + tag);
    assert(source.tag_name === tag && !source.draft, 'Expected a published GitHub release for ' + tag);
    // Validate the complete release before the first CNB request.
    const {files,channels} = isRuntime ? await runtimeAssets(source) : await appAssets(source, version);
    const names = Object.keys(files).filter(name => name.endsWith('.exe'));
    assert(names.length, 'No supported installer');
    const sums = names.map(name => sha(files[name]) + '  ' + name);
    files['SHA256SUMS.txt'] = Buffer.from(sums.join('\n') + '\n');
    if (verifyOnly) {
        console.log('Verified', tag, 'without publishing to CNB');
        return;
    }
    assert(process.env.CNB_RELEASE_TOKEN, 'Missing CNB_RELEASE_TOKEN');

    const body = (source.body || '') + '\n\n---\n\n[GitHub Release](https://github.com/'+repo+'/releases/tag/'+tag+')\n\nSHA-256\n\n    '+sums.join('\n    ');
    if (isRuntime) {
        // Keep earlier, versioned EXEs intact. Highlight only the current patch.
        const links = names.map(name => '[' + name + '](' + download(tag,name) + ')');
        await publish(tag, source.name || '.NET 10 Runtime', links.join('\n\n') + '\n\n' + body, true, files);
        return;
    }

    const releases = await api(gh,'?per_page=100');
    const newest = releases.find(r => !r.draft && r.prerelease === source.prerelease && appTag.test(r.tag_name))?.tag_name === tag;
    await publish(tag, source.name || tag, body, source.prerelease, files, newest && !source.prerelease);
    if (newest && Object.keys(channels).length) {
        await publish('updates','自动更新清单','供客户端校验版本使用。请在正式版本页面下载安装包。',true,channels);
    }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
    await mirror(process.env.RELEASE_TAG, {verifyOnly:process.argv.includes('--verify-only')});
}
