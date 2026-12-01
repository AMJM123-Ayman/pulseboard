import { api, ApiError, $, $$ } from './lib.js';

let mode = 'login';
const form = $('#auth-form');

function setMode(m) {
  mode = m;
  $$('.seg button').forEach(b => b.setAttribute('aria-selected', String(b.dataset.mode === m)));
  $('#title').textContent = m === 'login' ? 'Welcome back' : 'Create your account';
  $('#subtitle').textContent = m === 'login' ? 'Sign in to see your monitors.' : 'Free, and your first monitor runs in seconds.';
  $('#submit').textContent = m === 'login' ? 'Sign in' : 'Create account';
  form.password.autocomplete = m === 'login' ? 'current-password' : 'new-password';
  $('#pw-hint').textContent = m === 'register' ? 'At least 10 characters.' : '';
  $('#error').textContent = '';
}

async function signIn(email, password) {
  await api('/api/auth/login?useCookies=true', { method: 'POST', body: { email, password } });
  location.href = '/app';
}

form.addEventListener('submit', async e => {
  e.preventDefault();
  const email = form.email.value.trim(), password = form.password.value;
  $('#error').textContent = '';
  if (!form.checkValidity()) { $('#error').textContent = 'Enter an email and a password of at least 10 characters.'; return; }
  $('#submit').disabled = true;
  try {
    if (mode === 'register') await api('/api/auth/register', { method: 'POST', body: { email, password } });
    await signIn(email, password);
  } catch (err) {
    const errors = err instanceof ApiError && err.problem?.errors ? Object.values(err.problem.errors).flat() : [];
    $('#error').textContent = err.status === 401 ? 'Email or password is incorrect.'
      : err.status === 429 ? 'Too many attempts. Wait a minute and try again.'
      : errors[0] || err.message;
  } finally { $('#submit').disabled = false; }
});

$$('.seg button').forEach(b => b.addEventListener('click', () => setMode(b.dataset.mode)));

// The demo shortcut only shows on localhost, where the Development seed account exists.
if (['localhost', '127.0.0.1'].includes(location.hostname)) {
  $('#demo-box').hidden = false;
  $('#demo-btn').addEventListener('click', () => { form.email.value = 'demo@pulseboard.test'; form.password.value = 'demo-password-123'; setMode('login'); form.requestSubmit(); });
}

// Already signed in? Go straight to the dashboard.
fetch('/api/me', { credentials: 'same-origin' }).then(r => { if (r.ok) location.href = '/app'; });
