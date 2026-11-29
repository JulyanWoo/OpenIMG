({ origin, path, prompt }) => {
  if (location.origin !== origin || location.pathname !== path) return {};
  const normalized = (text) => (text ?? '').normalize('NFKC').replace(/\s+/gu, ' ').trim();
  const users = [...document.querySelectorAll('[data-message-author-role="user"], [data-user-message-bubble][data-user-message-has-prompt]')];
  if (users.length !== 1) return { ambiguous: users.length > 1 };
  const user = users[0];
  const text = user.querySelector('[data-search-result-target], .whitespace-pre-wrap') ?? user;
  if (normalized(text.innerText) === normalized(prompt)) return { user };
  const expand = [...user.querySelectorAll('button')].filter((button) =>
    button.getClientRects().length &&
    /^(mostrar más|ver más|show more|read more)$/iu.test(normalized(button.textContent)));
  if (expand.length === 1 && !expand[0].matches(':disabled,[aria-disabled="true"]')) {
    expand[0].click();
    return {};
  }
  return { ambiguous: true };
}
