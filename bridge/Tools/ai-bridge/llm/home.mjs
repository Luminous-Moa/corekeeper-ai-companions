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
  if (env.AI_BRIDGE_HOME) return env.AI_BRIDGE_HOME;
  return path.join(env.LOCALAPPDATA || path.join(os.homedir(), 'AppData', 'Local'), 'CoreKeeperAIBridge');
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

// NO_PROXY for a child sent to a local proxy (verify): this PC's own list with 127.0.0.1 and localhost added, so a
// company proxy in HTTP(S)_PROXY is not asked for the local address.
export const localNoProxy = (env = process.env) => [env.NO_PROXY || env.no_proxy, '127.0.0.1', 'localhost'].filter(Boolean).join(',');
