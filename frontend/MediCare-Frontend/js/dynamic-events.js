// Original cards are rendered with HTML strings. Delegate their actions without inline script.
const allowed = new Set([
  'openAuthOrLogin','openHelpModal','closeDrawer','handleGlobalSOS','handleSignOut',
  'toggleMenu','closeSidebar','openSidebar','closeHelpModal','resolveEmergencyIncident',
  'sendQuickPrompt','openLinkModal','unlinkPatientAction','deleteScheduleSlot',
  'addScheduleSlot','editMed','deleteMedicine','markCardAsRead','loadCaregiverProfiles',
  'handleMarkTakenClick','snoozeMedicineDose','openAddSlotModal','openAddMedicineModal',
  'markScheduleTaken','snoozeScheduleDose','openAddSlotModalForMed',
  'openEditContactModal','handleDeleteContact','openPatientClinicalModal','openEditLinkModal'
]);
window.encodeMediCareArg = value => encodeURIComponent(String(value)).replace(/'/g, '%27');
function splitActions(value) {
  const actions = [];
  let quote = null;
  let start = 0;
  for (let i = 0; i < value.length; i++) {
    const ch = value[i];
    if (quote) {
      if (ch === '\\') i++;
      else if (ch === quote) quote = null;
    } else if (ch === "'" || ch === '"') quote = ch;
    else if (ch === ';') {
      actions.push(value.slice(start, i).trim());
      start = i + 1;
    }
  }
  actions.push(value.slice(start).trim());
  return actions.filter(Boolean);
}
function argumentsFor(source, element) {
  const parts = source.match(/'(?:\\.|[^'])*'|"(?:\\.|[^"])*"|[^,]+/g) || [];
  return parts.map(part => {
    const value = part.trim();
    if (value === 'this') return element;
    if (value === 'null') return null;
    if (value === 'true') return true;
    if (value === 'false') return false;
    if (/^-?\d+(?:\.\d+)?$/.test(value)) return Number(value);
    if ((value.startsWith("'") && value.endsWith("'")) || (value.startsWith('"') && value.endsWith('"'))) return decodeURIComponent(value.slice(1, -1));
    throw new TypeError('Unsupported card action argument.');
  });
}
document.addEventListener('click', event => {
  const element = event.target.closest('[data-medicare-call]');
  if (!element) return;
  event.preventDefault();
  for (const source of splitActions(element.getAttribute('data-medicare-call'))) {
    if (source === 'return false') break;
    if (source === 'this.parentElement.remove()') { element.parentElement?.remove(); continue; }
    const match = /^(?:window\.)?([A-Za-z][A-Za-z0-9_]*)\((.*)\)$/.exec(source);
    if (!match || !allowed.has(match[1]) || typeof window[match[1]] !== 'function') continue;
    window[match[1]](...argumentsFor(match[2], element));
  }
});
