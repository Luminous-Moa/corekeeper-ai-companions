// mining-tools.mjs — what counts as a mining tool in the game knowledge's derived 'mineable_by' (build.mjs): a pick, a sledge,
// a drill, or a beam weapon that does not use mana — the mod's rule (Core/AIHandCapabilities.Mines). Equipment that only gives a
// mining bonus when worn (a ring, a necklace, a helm) is not a tool one mines with.
export function isMiningToolNode(n) {
  if (!n) return false;
  if (n.type === 'MiningPick' || n.type === 'Sledge' || n.type === 'DrillTool') return true;
  return n.type === 'BeamWeapon' && n.wMagic !== true;
}
