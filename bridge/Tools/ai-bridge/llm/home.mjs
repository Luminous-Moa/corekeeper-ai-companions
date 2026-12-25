// home.mjs — where the LLM layer's things are and what it runs on: the bridge's own folder (secrets, the CLIs' own
// configuration folders, the call folders, the user's config.json), the setup folder whose node_modules holds the
// pinned CLIs and SDKs (nothing outside it is used), and the one platform the pinned CLIs are for.
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

export const SETUP_DIR = path.join(path.dirname(fileURLToPath(import.meta.url)), '..', '..', 'ai-bridge-setup');

// The bridge's own folder: AI_BRIDGE_HOME, else %LOCALAPPDATA%\CoreKeeperAIBridge.
export function bridgeHome(env = process.env) {
  if (env.AI_BRIDGE_HOME) return path.resolve(env.AI_BRIDGE_HOME);
  return path.resolve(path.join(env.LOCALAPPDATA || path.join(os.homedir(), 'AppData', 'Local'), 'CoreKeeperAIBridge'));
}

// Whether setupDir lives inside Steam Workshop's managed item folder (updates wipe untracked files there).
export const isWorkshopSetupDir = (setupDir = SETUP_DIR) => /[\\/]steamapps[\\/]workshop[\\/]content[\\/]/i.test(String(setupDir || ''));

// Where node_modules (pinned CLIs & SDKs) lives: keep setupDir when node_modules is already there,
// otherwise use <bridgeHome>/deps if present (or when running from Steam Workshop).
export function resolveCliDir(env = process.env, setupDir = SETUP_DIR) {
  if (fs.existsSync(path.join(setupDir, 'node_modules'))) return setupDir;
  const homeDeps = path.join(bridgeHome(env), 'deps');
  if (fs.existsSync(path.join(homeDeps, 'node_modules')) || isWorkshopSetupDir(setupDir)) return homeDeps;
  return setupDir;
}

// Read-only runtime CLI directory lookup for bridge execution (honors AI_BRIDGE_CLI_DIR without altering setup.cmd installer targets).
export function resolveRuntimeCliDir(env = process.env, setupDir = SETUP_DIR) {
  if (env.AI_BRIDGE_CLI_DIR && fs.existsSync(path.join(env.AI_BRIDGE_CLI_DIR, 'node_modules'))) {
    return path.resolve(env.AI_BRIDGE_CLI_DIR);
  }
  return resolveCliDir(env, setupDir);
}

// Whether file is inside <cliDir>/node_modules (module lookup also climbs to the folders above, never used here).
// Both paths are compared as real paths: a junction or link on the way to the setup folder does not move it.
export function insideSetup(file, cliDir = SETUP_DIR) {
  let rel;
  try { rel = path.relative(fs.realpathSync(path.join(cliDir, 'node_modules')), fs.realpathSync(file)); } catch { return false; }
  return !!rel && !rel.startsWith('..') && !path.isAbsolute(rel);
}

// The CLIs are pinned for Windows x64 only: null there, else the detail of a 'spawn' failure.
export const platformProblem = ({ platform, arch } = process) =>
  (platform === 'win32' && arch === 'x64' ? null : `spawn: 지원하지 않는 플랫폼(${platform}-${arch}) — Windows x64만 지원`);
