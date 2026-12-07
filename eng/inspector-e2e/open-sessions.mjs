// Manual mode helper: opens one visible, connected Inspector window per session and keeps them open
// until this process is stopped (the start script stops it at teardown).
import { readState, openWindow, connect, showWorkForm } from './ui.mjs';

const state = readState(process.argv[2]);
let index = 0;
for (const session of state.sessions) {
  const { page } = await openWindow(session, index++, { slowMo: 120 });
  try {
    await connect(page, session);
    await showWorkForm(page, { firstTime: true });
    console.log(`session ${session.n}: connected to ${session.assigned} as ${session.owner}`);
  } catch (error) {
    console.log(`session ${session.n}: could not connect automatically (${error.message.split('\n')[0]}); switch the server on by hand`);
  }
}
// OAuth mode (-WithAuth): one window per user, NOT connected (the person signs in). Each openWindow() starts its own
// browser process, so the Keycloak single-sign-on cookie of alice is not shared with bob.
for (const user of state.auth?.sessions ?? []) {
  const { page } = await openWindow(user, index++, { slowMo: 0 });
  await page.goto(user.url);
  console.log(`auth ${user.user}: window open, not connected`);
}
setInterval(() => {}, 60000);
