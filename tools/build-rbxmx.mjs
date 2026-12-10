#!/usr/bin/env node
// Generates a drag-and-drop Roblox Studio XML model (.rbxmx) wrapping sdk-luau/CombatTelemetry.lua
// as a ModuleScript named "CombatTelemetry". Zero external dependencies.
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import { dirname, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const repoRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..')
const sdkPath = resolve(repoRoot, 'sdk-luau', 'CombatTelemetry.lua')
const outPath = resolve(process.argv[2] ?? resolve(repoRoot, 'CombatTelemetry.rbxmx'))

const source = readFileSync(sdkPath, 'utf8')
// Escape any CDATA terminator sequence inside Luau source so the XML stays strictly well-formed.
const escaped = source.replaceAll(']]>', ']]]]><![CDATA[>')

const xml = [
  '<roblox xmlns:xmime="http://www.w3.org/2005/05/xmlmime" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xsi:noNamespaceSchemaLocation="http://www.roblox.com/roblox.xsd" version="4">',
  '\t<External>null</External>',
  '\t<External>nil</External>',
  '\t<Item class="ModuleScript" referent="RBX0">',
  '\t\t<Properties>',
  '\t\t\t<string name="Name">CombatTelemetry</string>',
  `\t\t\t<ProtectedString name="Source"><![CDATA[${escaped}]]></ProtectedString>`,
  '\t\t</Properties>',
  '\t</Item>',
  '</roblox>',
  '',
].join('\n')

mkdirSync(dirname(outPath), { recursive: true })
writeFileSync(outPath, xml, 'utf8')
console.log(`Generated ${outPath} (${xml.length} bytes)`)
