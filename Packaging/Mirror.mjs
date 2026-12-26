import { createHash, verify } from 'node:crypto';
import { readFileSync } from 'node:fs';
import assert from 'node:assert/strict';
import { setTimeout as delay } from 'node:timers/promises';

const repo = 'yyckn/douyin-desktop';
const gh = 'https://api.github.com/repos/' + repo + '/releases';
const cnb = 'https://api.cnb.cool/' + repo + '/-/releases';
const tag = process.env.RELEASE_TAG;
const version = /^v?(\d+\.\d+\.\d+)(?:[-+][a-zA-Z0-9._-]+)?$/.exec(tag)?.[1];
assert(version, 'Invalid release tag');
const [major,minor] = version.split('.').map(Number);
const requireBoth = major > 1 || (major === 1 && minor >= 7);
const installerName = arch => 'Douyin_Desktop-Setup-v' + version + '-' + arch + '.exe';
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

const source = await api(gh, '/tags/' + tag);
assert(source.tag_name === tag && !source.draft);
async function asset(name, limit) {
    const info = source.assets.find(a => a.name === name);
    assert(info && info.size > 0 && info.size <= limit, 'Missing or oversized ' + name);
    assert.equal(info.browser_download_url, 'https://github.com/' + repo + '/releases/download/' + tag + '/' + name);
    const response = await request(info.browser_download_url, {redirect:'follow'});
    const bytes = Buffer.from(await response.arrayBuffer());
    assert.equal(bytes.length, info.size);
    assert.equal('sha256:' + sha(bytes), info.digest);
    return bytes;
}

// Validate the complete release before writing anything to CNB.
const files = {};
const channels = {};
const sums = [];
for (const arch of ['x64','arm64']) {
    const installer = installerName(arch);
    if (!requireBoth && !source.assets.some(a => a.name === installer)) continue;
    const suffix = arch === 'arm64' ? '-arm64' : '';
    const canonical = 'update' + suffix + '.json';
    const bytes = await asset(installer, 512*1024*1024);
    const digest = sha(bytes);
    // The installer produces update.json. Versioned copies are also valid attachments.
    const manifest = [canonical, 'update-' + version + suffix + '.json'].find(name =>
        source.assets.some(a => a.name === name));
    const signed = arch === 'x64' && tag === '1.3.0' ? readFileSync('Packaging/update-1.3.0.json') :
        manifest ? await asset(manifest, 8192) : null;
    if (requireBoth) assert(signed, 'Missing signed ' + canonical);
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
    sums.push(digest + '  ' + installer);
    if (signed) {
        files[canonical] = signed;
        channels[(source.prerelease ? 'preview' : 'stable') + suffix + '.json'] = signed;
    } else console.warn('::warning::No signed ' + canonical + '; channel unchanged.');
}
assert(sums.length, 'No supported installer');
files['SHA256SUMS.txt'] = Buffer.from(sums.join('\n') + '\n');
if (process.argv.includes('--verify-only')) process.exit(0);
assert(process.env.CNB_RELEASE_TOKEN, 'Missing CNB_RELEASE_TOKEN');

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
            const publicFile = await request('https://cnb.cool/'+repo+'/-/releases/download/'+tagName+'/'+filename,{redirect:'follow'});
            assert.equal(sha(Buffer.from(await publicFile.arrayBuffer())), sha(data), 'Refusing to replace installer');
            continue;
        }
        await upload(release.id,filename,data,!!old);
    }
    await api(cnb, '/'+release.id,'PATCH',{...meta,draft:false});
    console.log('Published', tagName);
}

const releases = await api(gh,'?per_page=100');
const newest = releases.find(r => !r.draft && r.prerelease === source.prerelease)?.tag_name === tag;
const body = (source.body || '') + '\n\n---\n\n[GitHub Release](https://github.com/'+repo+'/releases/tag/'+tag+')\n\nSHA-256\n\n    '+sums.join('\n    ');
await publish(tag, source.name || tag, body, source.prerelease, files, newest && !source.prerelease);
if (newest && Object.keys(channels).length) {
    await publish('updates','自动更新清单','供客户端校验版本使用。请在正式版本页面下载安装包。',true,channels);
}
