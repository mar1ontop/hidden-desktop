const fs = require('fs');
const dns = require('dns').promises;
const net = require('net');


function loadExtractor(name) {
    return require(`@consumet/extensions/dist/extractors/${name}`).default;
}

let _animeProviders = null;

function loadAnimeProvider(provider) {
    if (!_animeProviders) {
        const { ANIME } = require('@consumet/extensions');
        _animeProviders = {
            hianime: ANIME.Hianime,
            aniwatch: ANIME.Hianime,
            animekai: ANIME.AnimeKai,
            animepahe: ANIME.AnimePahe,
        };
    }
    const Provider = _animeProviders[provider];
    return Provider ? new Provider() : null;
}

function isPrivateAddress(address) {
    const version = net.isIP(address);
    if (version === 4) {
        const octets = address.split('.').map(Number);
        return octets[0] === 10 || octets[0] === 127 ||
            (octets[0] === 172 && octets[1] >= 16 && octets[1] <= 31) ||
            (octets[0] === 192 && octets[1] === 168) ||
            (octets[0] === 169 && octets[1] === 254) ||
            (octets[0] === 100 && octets[1] >= 64 && octets[1] <= 127) ||
            octets[0] === 0 || octets[0] >= 224;
    }
    if (version === 6) {
        const value = address.toLowerCase();
        return value === '::1' || value === '::' || value.startsWith('fc') ||
            value.startsWith('fd') || value.startsWith('fe8') || value.startsWith('fe9') ||
            value.startsWith('fea') || value.startsWith('feb') || value.startsWith('ff');
    }
    return true;
}

async function assertPublicUrl(raw) {
    const parsed = new URL(raw);
    if (!['http:', 'https:'].includes(parsed.protocol) || parsed.username || parsed.password) {
        throw new Error('unsafe URL');
    }
    const host = parsed.hostname.replace(/^\[|\]$/g, '');
    if (net.isIP(host)) {
        if (isPrivateAddress(host)) throw new Error('unsafe URL');
        return parsed;
    }
    if (!host || host === 'localhost' || host.endsWith('.localhost') || host.endsWith('.local') || host.endsWith('.internal')) {
        throw new Error('unsafe URL');
    }
    const records = await dns.lookup(host, { all: true, verbatim: true });
    if (!records.length || records.some(record => isPrivateAddress(record.address))) {
        throw new Error('unsafe URL');
    }
    return parsed;
}


const EXTRACTORS = [
    {
        match: ["kwik"], module: "kwik", preferM3U8: false,
        subtitles: "all", useLanguageFallback: false,
        defaultHeaders: { Referer: "https://kwik.cx/" },
    },
    {
        match: ["megacloud", "rabbitstream", "rapid-cloud", "megaplay", "kisskh"],
        module: "megacloud", preferM3U8: true,
        subtitles: "filtered", useLanguageFallback: true, defaultHeaders: {},
    },
    {
        match: ["gogocdn", "anihdplay"], module: "gogocdn", preferM3U8: false,
        subtitles: "none", useLanguageFallback: false, defaultHeaders: {},
    },
    {
        match: ["filemoon"], module: "filemoon", preferM3U8: false,
        subtitles: "all", useLanguageFallback: false, defaultHeaders: {},
    },
    {
        match: ["streamtape"], module: "streamtape", preferM3U8: false,
        subtitles: "none", useLanguageFallback: false, defaultHeaders: {},
    },
    {
        match: ["streamwish"], module: "streamwish", preferM3U8: false,
        subtitles: "all", useLanguageFallback: false, defaultHeaders: {},
    },
    {
        match: ["vidhide"], module: "vidhide", preferM3U8: false,
        subtitles: "all", useLanguageFallback: false, defaultHeaders: {},
    },
];

function formatSubtitles(tracks, mode, useLanguageFallback) {
    if (mode === "none") return [];
    const rows = (tracks || []).filter(s => s && s.url);
    const list = mode === "filtered" ? rows.filter(s => s.lang !== "Thumbnails") : rows;
    return list.map(s => ({
        url: s.url,
        lang: useLanguageFallback ? (s.lang || s.language || "English") : (s.lang || "English"),
    }));
}

function pickStreamSource(sources, preferM3U8) {
    const usable = (sources || []).filter(s => s && typeof s.url === "string" && s.url);
    if (preferM3U8) return usable.find(s => s.isM3U8 || s.url.includes(".m3u8")) || usable[0];
    return usable[0];
}

async function runExtractor(spec, parsedUrl) {
    const Extractor = loadExtractor(spec.module);
    const instance = new Extractor();
    const res = await instance.extract(parsedUrl);
    if (!res || !res.sources || res.sources.length === 0) return null;
    const stream = pickStreamSource(res.sources, spec.preferM3U8);
    if (!stream) return null;
    return {
        stream_url: stream.url,
        subtitles: formatSubtitles(res.subtitles, spec.subtitles, spec.useLanguageFallback),
        headers: res.headers || { ...spec.defaultHeaders },
    };
}

async function run() {
    let rawInput = process.argv[2];
    if (!rawInput) {
        try {
            rawInput = fs.readFileSync(0, 'utf-8');
        } catch (e) {}
    }

    if (!rawInput || !rawInput.trim()) {
        console.log(JSON.stringify({ status: "error", message: "No input provided" }));
        process.exit(1);
    }

    try {
        const req = JSON.parse(rawInput);
        const { action, url, provider, episode_id } = req;

        if (action === "extract_embed" && url) {
            const parsedUrl = await assertPublicUrl(url);
            const spec = EXTRACTORS.find(entry => entry.match.some(host => parsedUrl.hostname.includes(host)));
            let result = null;
            if (spec) {
                try {
                    result = await runExtractor(spec, parsedUrl);
                } catch (e) {

                }
            }

            if (result) {
                console.log(JSON.stringify({ status: "ok", ...result }));
                process.exit(0);
            }
        } else if (action === "fetch_provider" && provider && episode_id) {
            const providerInst = loadAnimeProvider(provider);

            if (providerInst) {
                try {
                    const sources = await providerInst.fetchEpisodeSources(episode_id);
                    if (sources && sources.sources && sources.sources.length > 0) {
                        const m3u8 = pickStreamSource(sources.sources, true);
                        if (m3u8) {
                            console.log(JSON.stringify({
                                status: "ok",
                                stream_url: m3u8.url,
                                subtitles: formatSubtitles(sources.subtitles, "filtered", false),
                                headers: sources.headers || {}
                            }));
                            process.exit(0);
                        }
                    }
                } catch (e) {

                }
            }
        }

        console.log(JSON.stringify({ status: "not_found", message: "No stream resolved" }));
    } catch (err) {
        console.log(JSON.stringify({ status: "error", message: err.message || String(err) }));
    }
}

run();
