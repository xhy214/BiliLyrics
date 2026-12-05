import { openSync, readSync, closeSync } from 'node:fs'

const [archive] = process.argv.slice(2)
if (!archive) throw new Error('An ASAR archive path is required')
const file = openSync(archive, 'r')
function read(position, length) {
  const buffer = Buffer.alloc(length)
  if (readSync(file, buffer, 0, length, position) !== length) throw new Error('Truncated ASAR')
  return buffer
}
try {
  const header = read(0, 16)
  const size = header.readUInt32LE(4)
  const jsonSize = header.readUInt32LE(12)
  if (jsonSize > size || size > 128 * 1024 * 1024) throw new Error('Invalid ASAR header')
  const index = JSON.parse(read(16, jsonSize).toString('utf8'))
  const markers = new Map([
    ['standard track', /textTracks|VTTCue|activeCues/g],
    ['native subtitle', /subtitle_url|subtitleUrl|subtitleList|subtitle\.bfs/g],
    ['player time', /currentTime|timeupdate/g],
    ['bridge', /contextBridge|ipcRenderer/g],
    ['video URL', /bilipc:\/\/|bilibili\.com\/video\//g]
  ])
  const matches = new Map()
  const routes = new Set()
  const playerMembers = new Set()
  const navigation = new Set()
  const openPlayerSignatures = []
  const nativeCaptions = new Map()
  const subtitleStore = new Map()
  function walk(entries, prefix = '') {
    for (const [name, entry] of Object.entries(entries)) {
      const path = prefix + name
      if (entry.files) {
        walk(entry.files, path + '/')
      } else if (!entry.unpacked && entry.offset !== undefined &&
                 /\.(js|cjs|mjs|html)$/.test(name) && entry.size <= 32 * 1024 * 1024) {
        const source = read(8 + size + Number(entry.offset), entry.size).toString('utf8')
        if (path.endsWith('/core.js') || path.includes('/player.')) {
          for (const token of ['currentSubtitle', 'setTextTrack', 'getTextTracks', 'subtitle_url', 'getSubtitleSwitchedText']) {
            if (nativeCaptions.has(token)) continue
            const position = source.indexOf(token)
            if (position >= 0) nativeCaptions.set(token, source.slice(Math.max(0, position - 90), position + 180))
          }
        }
        if (path.endsWith('/core.js') || path.includes('/player.')) {
          const needles = {
            selected: /get currentSubtitle\(/,
            body: /\.body\.map|\.body\.forEach/,
            store: /this\.subtitleStore\s*=/,
            cues: /this\.subtitleLanguageMap\s*=/,
            media: /bwp-video/
          }
          for (const [key, regex] of Object.entries(needles)) {
            const position = source.search(regex)
            if (position >= 0 && !subtitleStore.has(key))
              subtitleStore.set(key, source.slice(Math.max(0, position - 100), position + 480))
          }
        }
        if (path === 'render/assets/index.2868c994.js') {
          const launch = source.lastIndexOf('"window/openPlayerWindow"')
          const position = source.lastIndexOf('b=async', launch)
          if (position >= 0) console.log('Share resolver:', JSON.stringify(source.slice(position, Math.min(launch, position + 2600))))
        }
        for (const match of source.matchAll(/bilipc:\/\/[a-zA-Z/_-]+/g))
          routes.add(match[0])
        if (path.endsWith('/core.js') || /\/player\.[\w]+\.js$/.test(path)) {
          for (const match of source.matchAll(/\b(?:get|set|select|load|update|switch|show|hide|current|selected|active)\w*(?:Subtitle|TextTrack|Caption)\w*\b/gi))
            playerMembers.add(match[0])
        }
        if (/render\/assets\/(?:index|player)\.[\w]+\.js$/.test(path)) {
          for (const match of source.matchAll(/["'](?:player|video|window|search)\/[a-zA-Z][a-zA-Z0-9_]+["']/g))
            navigation.add(match[0])
        }
        for (const match of source.matchAll(/["']window\/openPlayerWindow["']/g)) {
          if (openPlayerSignatures.length < 8)
            openPlayerSignatures.push([path, source.slice(Math.max(0, match.index - 110), match.index + 300)])
        }
        for (const [label, pattern] of markers) {
          const count = Array.from(source.matchAll(pattern)).length
          if (!count) continue
          if (!matches.has(label)) matches.set(label, [])
          matches.get(label).push([path, count])
        }
      }
    }
  }
  walk(index.files)
  for (const [name, context] of subtitleStore)
    console.log('Subtitle store:', name, JSON.stringify(context))
  for (const [name, context] of nativeCaptions)
    console.log('Caption interface:', name, JSON.stringify(context))
  console.log('Official protocol routes:', Array.from(routes).slice(0, 35).join(', '))
  console.log('Open player call shape:', JSON.stringify(openPlayerSignatures))
  console.log('Navigation calls:', Array.from(navigation).filter(name => /open|play|video|search/i.test(name)).slice(0, 45).join(', '))
  console.log('Player subtitle members:', Array.from(playerMembers).slice(0, 40).join(', '))
  for (const [label, entries] of matches) {
    const strongest = entries.sort((a, b) => b[1] - a[1]).slice(0, 4)
    console.log(`${label}: ${strongest.map(([path, count]) => `${path} (${count})`).join(', ')}`)
  }
} finally {
  closeSync(file)
}
