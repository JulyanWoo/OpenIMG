({ origin, path, prompt }, readConversation) => {
  if (location.origin !== origin || location.pathname !== path) return 'waiting';
  const visible = (node) => {
    const rect = node.getBoundingClientRect();
    return rect.width > 0 && rect.height > 0 && getComputedStyle(node).visibility === 'visible';
  };
  const normalize = (text) => (text ?? '').normalize('NFKC').replace(/\s+/gu, ' ').trim();
  const source = (image) => image.currentSrc || image.src;
  const loaded = (image) => visible(image) && image.complete && image.naturalWidth > 120 && image.naturalHeight > 120;
  const downloadControls = (root) => [...root.querySelectorAll('button, a, [role="button"]')].filter((control) => {
    const labels = [control.getAttribute('aria-label'), control.title, control.textContent, control.getAttribute('data-testid')];
    return labels.some((label) => /^(?:download|download image|download-button|download-image-button|descargar|descargar imagen|guardar imagen|save image)$/i.test(normalize(label))) &&
      visible(control) && !control.matches(':disabled, [aria-disabled="true"]');
  });
  const { user, ambiguous } = readConversation({ origin, path, prompt });
  window.__openimgSelectionTrace = ambiguous ? 'prompt mismatch' : !user ? 'awaiting prompt' : 'prompt verified';
  if (ambiguous) return 'ambiguous';
  if (!user) return 'waiting';

  const key = JSON.stringify([path, prompt]);
  const state = window.__openimgRustCandidate?.key === key ? window.__openimgRustCandidate : { key };
  window.__openimgRustCandidate = state;
  if ([...document.querySelectorAll('[data-testid="stop-button"], button[aria-label="Stop generating"], button[aria-label="Detener generación"], button[aria-label="Detener la generación"]')].some(visible)) {
    state.last = null;
    return 'waiting';
  }

  const isAfterUser = (node) => Boolean(user.compareDocumentPosition(node) & Node.DOCUMENT_POSITION_FOLLOWING);
  const controlSelector = 'button, [role="button"], [role="tab"]';
  const labels = (node) => [node.getAttribute('aria-label'), node.textContent].map(normalize);
  const matching = (root, pattern) => [...root.querySelectorAll(controlSelector)]
    .filter((node) => visible(node) && labels(node).some((label) => pattern.test(label)));
  const disabled = (node) => node.matches(':disabled, [aria-disabled="true"], [data-disabled]:not([data-disabled="false"])');
  const preferenceTitle = (node) => /^(?:¿qué opción prefieres\?|which option do you prefer\?)$/iu.test(normalize(node.textContent));
  const preferenceTitles = [...document.querySelectorAll('h1, h2, h3, [role="heading"], div, p, span')]
    .filter((node) => node.textContent.length < 70 && preferenceTitle(node) && visible(node) &&
      ![...node.children].some(preferenceTitle));
  if (preferenceTitles.length) {
    window.__openimgSelectionTrace = 'preference question';
    if (preferenceTitles.length !== 1 || state.clicked) return 'waiting';
    // The narrow layout uses tabs for preview and a separate confirmation action.
    for (let panel = preferenceTitles[0].parentElement; panel; panel = panel.parentElement) {
      const first = matching(panel, /^(?:opción|option) 1$/iu);
      const second = matching(panel, /^(?:opción|option) 2$/iu);
      const confirm = matching(panel, /^(?:prefiero esta opción|i prefer this option)$/iu);
      if (first.length !== 1 || second.length !== 1 || confirm.length !== 1) continue;
      window.__openimgSelectionTrace = 'preference controls found';
      if (!state.optionOne) {
        if (disabled(first[0])) return 'waiting';
        state.optionOne = true;
        state.last = null;
        if (!first[0].matches('[aria-checked="true"], [aria-selected="true"], [aria-pressed="true"]')) first[0].click();
        return 'waiting';
      }
      if (first[0].matches('[aria-checked="false"], [aria-selected="false"], [aria-pressed="false"]') ||
          second[0].matches('[aria-checked="true"], [aria-selected="true"], [aria-pressed="true"]')) return 'waiting';
      if (!state.choiceClicked && !disabled(confirm[0])) {
        state.choiceClicked = true;
        confirm[0].click();
        return 'responseChosen';
      }
      const controlledId = first[0].getAttribute('aria-controls');
      const controlled = controlledId && document.getElementById(controlledId);
      const imagePanel = controlled && panel.contains(controlled) ? controlled : panel;
      const images = [...imagePanel.querySelectorAll('img')].filter((image) =>
        loaded(image) && !image.closest('[hidden]'));
      window.__openimgSelectionTrace = `visible preference images: ${images.length}`;
      if (images.length !== 1) return 'waiting';
      for (let tile = images[0].parentElement; tile; tile = tile.parentElement) {
        const downloads = tile.matches('[data-web-image-tile]') ?
          [...new Set([...downloadControls(tile), ...matching(tile, /^(?:guardar|save)$/iu).filter((control) => !disabled(control))])] :
          downloadControls(tile);
        if (tile === panel || downloads.length) window.__openimgSelectionTrace = `preference downloads: ${downloads.length}`;
        if (downloads.length > 1) return 'waiting';
        if (downloads.length === 1) {
          const signature = source(images[0]);
          if (state.preferenceImage !== signature) {
            state.preferenceImage = signature;
            state.preferenceImageSince = performance.now();
            return 'waiting';
          }
          if (performance.now() - state.preferenceImageSince < 1400) return 'waiting';
          state.clicked = true;
          downloads[0].click();
          return 'downloadClicked';
        }
        if (tile === imagePanel) break;
      }
      return 'waiting';
    }
    return 'waiting';
  }
  const buttons = [...document.querySelectorAll('main button, main [role="button"], [role="dialog"] button, dialog[open] button')]
    .filter((node) => isAfterUser(node) && visible(node) && !node.closest('form'));
  const numberedChoice = (number) => buttons.filter((node) => labels(node).some((label) =>
    new RegExp(`^(?:(?:elegir|seleccionar|prefiero) (?:la )?|(?:choose|select|i prefer) )?(?:respuesta|opción|response|option) ${number}$`, 'iu').test(label)));
  const first = numberedChoice(1);
  const second = numberedChoice(2);
  const preferences = buttons.filter((node) => labels(node).some((label) =>
    /^(?:prefiero esta respuesta|i prefer this response)$/iu.test(label)));
  const choice = first.length === 1 && second.length === 1 ? first[0] :
    preferences.length === 2 ? preferences[0] : null;
  if (choice) {
    if (state.choiceClicked || choice.matches(':disabled, [aria-disabled="true"]')) return 'waiting';
    state.choiceClicked = true;
    state.last = null;
    choice.click();
    return 'responseChosen';
  }
  if (first.length || second.length || preferences.length) return 'waiting';

  const assistants = [...document.querySelectorAll('[data-message-author-role="assistant"]')].filter(isAfterUser);
  if (assistants.length > 1) return state.choiceClicked ? 'waiting' : 'ambiguous';
  const dialogSelector = 'dialog[open], [role="dialog"], [aria-modal="true"]';
  const excluded = `form, ${dialogSelector}, [data-message-author-role="user"]`;
  const galleries = [...document.querySelectorAll('[data-testid="generated-image-gallery"], [data-testid="image-carousel"], [aria-roledescription="carousel"]')]
    .filter((node) => isAfterUser(node) && !node.closest(excluded));
  const scoped = [...new Set(assistants.concat(galleries))];
  const firstTile = galleries[0]?.querySelector('[data-testid="generated-image-preview"], [data-web-image-tile]');
  const firstGeneratedImage = firstTile?.querySelector('img') ?? galleries[0]?.querySelector('img');
  const images = [...new Set(scoped.flatMap((scope) => [...scope.querySelectorAll('img')]))]
    .filter((image) => loaded(image) && !image.closest(excluded) && !/avatar|profile/i.test(image.alt));
  const candidates = new Map(images.map((image) => [source(image), image]));
  if (!firstGeneratedImage && candidates.size > 1) return 'ambiguous';
  const image = firstGeneratedImage ?? candidates.values().next().value;
  if (!image || !loaded(image)) {
    if (firstGeneratedImage && firstGeneratedImage.getClientRects().length &&
        state.scrolledFirst !== firstGeneratedImage) {
      state.scrolledFirst = firstGeneratedImage;
      firstGeneratedImage.scrollIntoView({ block: 'nearest', inline: 'nearest' });
    }
    state.last = null;
    return 'waiting';
  }
  const url = source(image);
  if (state.viewerSource && state.viewerSource !== url) return 'ambiguous';
  const signature = JSON.stringify([url, image.naturalWidth, image.naturalHeight]);
  if (state.last !== signature) {
    state.last = signature;
    state.stableSince = performance.now();
    return 'waiting';
  }
  if (performance.now() - state.stableSince < 1400) return 'waiting';
  if (state.clicked) return 'waiting';

  const viewers = [...document.querySelectorAll(dialogSelector)].filter((dialog) => {
    if (!visible(dialog)) return false;
    const active = [...dialog.querySelectorAll('img')].filter((item) =>
      loaded(item) && !item.closest('[aria-hidden="true"]'));
    return active.length === 1 && source(active[0]) === url;
  });
  if (viewers.length > 1) return 'ambiguous';
  const inlineScope = image.closest('[data-web-image-tile]') ??
    (candidates.size === 1 ? image.closest('[data-testid="generated-image-gallery"], [data-message-author-role="assistant"]') : null);
  const controls = viewers.length === 1 ? downloadControls(viewers[0]) :
    (!state.viewerSource && inlineScope ? downloadControls(inlineScope) : []);
  if (controls.length > 1) return 'ambiguous';
  if (controls.length === 1) {
    state.clicked = true;
    controls[0].click();
    return 'downloadClicked';
  }
  if (!state.viewerSource && !viewers.length) {
    state.viewerSource = url;
    image.scrollIntoView({ block: 'center' });
    image.click();
    return 'viewerOpened';
  }
  return 'waiting';
}
