(origin) => {
  const allowed = () => location.origin === origin && location.pathname === '/';
  const visible = (node) => {
    const bounds = node.getBoundingClientRect();
    return bounds.width > 0 && bounds.height > 0 && getComputedStyle(node).visibility === 'visible';
  };
  const composer = () => {
    const editors = [...document.querySelectorAll(
      '#prompt-textarea[contenteditable="true"], textarea#prompt-textarea, textarea#mobile-composer-prompt[data-mobile-composer-prompt], [contenteditable="true"][role="textbox"][data-composer-markdown]'
    )].filter(visible);
    return editors.length === 1 ? editors[0] : null;
  };
  const signInRequired = () => Boolean(
    composer()?.closest('form')?.querySelector('[data-no-auth-bidi-composer-entrypoint]')
  );
  const content = (element) => element.value ?? element.innerText ?? '';
  const normalized = (text) => text.normalize('NFKC').replace(/\s+/gu, ' ').trim();
  const isPreviousPrompt = (editor, previous) =>
    Boolean(editor && previous && normalized(content(editor)) === normalized(previous));
  const clearText = (editor) => {
    editor.focus();
    if (editor instanceof HTMLTextAreaElement) {
      Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(editor, '');
      editor.dispatchEvent(new InputEvent('input', { bubbles: true, inputType: 'deleteContentBackward' }));
    } else if (editor.isContentEditable) {
      const selection = window.getSelection();
      const range = document.createRange();
      range.selectNodeContents(editor);
      selection.removeAllRanges();
      selection.addRange(range);
      document.execCommand('delete', false);
    }
  };
  const fileInput = () => {
    const inputs = [...document.querySelectorAll('input[type="file"]')].filter((input) =>
      !input.disabled && !input.hasAttribute('webkitdirectory') && !input.hasAttribute('capture') &&
      (!input.accept || /image|\.png|\.jpe?g|\.webp/i.test(input.accept)));
    const form = composer()?.closest('form');
    if (composer()?.id === 'mobile-composer-prompt') {
      const photos = inputs.filter((input) =>
        form?.contains(input) && input.id === 'octane-mobile-composer-photos-input');
      return photos.length === 1 ? photos[0] : null;
    }
    if (composer()?.hasAttribute('data-composer-markdown')) {
      const photos = inputs.filter((input) =>
        form?.contains(input) && input.accept.trim().toLowerCase() === 'image/*');
      return photos.length === 1 ? photos[0] : null;
    }
    const scoped = inputs.filter((input) => form?.contains(input));
    if (scoped.length === 1) return scoped[0];
    return scoped.length === 0 && inputs.length === 1 ? inputs[0] : null;
  };
  const hasAttachments = () => [...document.querySelectorAll('input[type="file"]')].some((input) => input.files.length) ||
    Boolean(composer()?.closest('form')?.querySelector('[data-testid*="attachment-preview"], [data-testid*="file-preview"], [data-testid*="upload-preview"], [data-testid*="file-thumbnail"], img[src^="blob:"], img[src^="data:image/"]'));
  const localPreviews = (form) => [...form.querySelectorAll('img[src^="blob:"], img[src^="data:image/"]')].filter(visible);
  const matchesLocalPreview = async (url, size, sha256) => {
    if (size > 64 * 1024 * 1024) return false;
    try {
      let bytes;
      const data = /^data:image\/[a-z0-9.+-]+;base64,/i.exec(url);
      if (data) {
        const encoded = url.slice(data[0].length);
        if (encoded.length !== Math.ceil(size / 3) * 4) return false;
        bytes = Uint8Array.from(atob(encoded), (char) => char.charCodeAt(0));
      } else if (url.startsWith(`blob:${origin}/`)) {
        bytes = await (await fetch(url)).arrayBuffer();
      } else {
        return false;
      }
      if (bytes.byteLength !== size) return false;
      const digest = await crypto.subtle.digest('SHA-256', bytes);
      return [...new Uint8Array(digest)].map((byte) => byte.toString(16).padStart(2, '0')).join('') === sha256;
    } catch {
      return false;
    }
  };
  const sendControl = async (prompt, name, size, sha256) => {
    if (!allowed() || signInRequired()) return null;
    const element = composer();
    const form = element?.closest('form');
    if (!form || normalized(content(element)) !== normalized(prompt)) return null;
    if (document.querySelector('[data-message-author-role="user"], [data-testid="stop-button"]')) return null;
    const files = [...form.querySelectorAll('input[type="file"]')].flatMap((input) => [...input.files]);
    if (files.length && (files.length !== 1 || files[0].name !== name || files[0].size !== size)) return null;
    if (!files.length) {
      const previews = [...form.querySelectorAll('[data-testid*="attachment-preview"], [data-testid*="file-preview"], [data-testid*="upload-preview"], [data-testid*="file-thumbnail"]')];
      const matching = previews.filter((node) => node.getClientRects().length &&
        [node.getAttribute('title'), node.getAttribute('aria-label'), node.innerText?.trim()].includes(name));
      if (matching.length !== 1 || previews.filter((node) => node.getClientRects().length).length !== 1) {
        if (previews.some(visible) || !element.hasAttribute('data-composer-markdown')) return null;
        const local = localPreviews(form);
        if (local.length !== 1) return null;
        const src = local[0].src;
        if (!await matchesLocalPreview(src, size, sha256)) return null;
        const current = localPreviews(form);
        if (!allowed() || signInRequired() || composer() !== element ||
            normalized(content(element)) !== normalized(prompt) ||
            current.length !== 1 || current[0] !== local[0] || current[0].src !== src ||
            [...form.querySelectorAll('input[type="file"]')].some((input) => input.files.length)) return null;
      }
    }
    const controls = [...form.querySelectorAll('button[data-testid="send-button"], button[type="submit"][data-composer-submit], button[aria-label="Send prompt"], button[aria-label="Send"], button[aria-label="Enviar mensaje"], button[aria-label="Enviar"]')].filter(visible);
    if (controls.length !== 1 ||
        controls[0].matches(':disabled, [aria-disabled="true"], [data-visually-disabled]:not([data-visually-disabled="false"])')) return null;
    return controls[0];
  };
  return {
    diagnostic(previous) {
      const editor = composer();
      const scopeShape = (node) => Array.from({length: 7}, () => {
        if (!node) return null;
        const shape = {
          tag: node.tagName, role: node.getAttribute('role'), testId: node.getAttribute('data-testid'),
          label: node.getAttribute('aria-label'),
          textLength: node.innerText?.length ?? 0,
          dataAttributes: node.getAttributeNames().filter((name) => name.startsWith('data-'))
        };
        node = node.parentElement;
        return shape;
      }).filter(Boolean);
      const turnSignals = location.pathname.startsWith('/c/') ? [...document.querySelectorAll('article, [data-message-author-role], [data-message-role], [data-turn], [role="article"], [data-testid*="conversation-turn"], [data-testid*="generated-image"]')].slice(0, 18).map((node) => ({
        tag: node.tagName, role: node.getAttribute('role'),
        author: node.getAttribute('data-message-author-role') || node.getAttribute('data-message-role') || node.getAttribute('data-turn'),
        testId: node.getAttribute('data-testid'), textLength: node.innerText?.length ?? 0,
        images: node.querySelectorAll('img').length,
        dataAttributes: node.getAttributeNames().filter((name) => name.startsWith('data-'))
      })) : [];
      return {
        ready: document.readyState === 'complete',
        preferenceControls: [...document.querySelectorAll('button, [role="button"], [role="tab"]')].filter((node) =>
          /^(?:opción [12]|option [12]|prefiero esta opción|i prefer this option|descargar(?: imagen)?|download(?: image)?)$/iu.test(
            (node.getAttribute('aria-label') || node.textContent).trim()
          )
        ).slice(0, 16).map((node) => ({
          label: (node.getAttribute('aria-label') || node.textContent).trim(),
          disabled: node.matches(':disabled, [aria-disabled="true"]'),
          selected: node.getAttribute('aria-selected'),
          pressed: node.getAttribute('aria-pressed'),
          visible: visible(node),
          testId: node.getAttribute('data-testid')
        })),
        preferencePanel: [...document.querySelectorAll('[role="dialog"], dialog[open], [aria-modal="true"]')]
          .filter((node) => visible(node) && /qué opción prefieres|which option do you prefer/iu.test(node.textContent))
          .map((node) => ({
            controls: [...node.querySelectorAll('button, a, [role="button"], [role="tab"]')].slice(0, 30).map((button) => ({
              label: button.getAttribute('aria-label'),
              text: button.textContent.trim().slice(0, 50),
              title: button.title,
              attributes: button.getAttributeNames(),
              testId: button.getAttribute('data-testid'),
              visible: visible(button),
              disabled: button.matches(':disabled, [aria-disabled="true"]')
            })),
            images: [...node.querySelectorAll('img')].slice(0, 10).map((image) => ({
              scope: scopeShape(image),
              visible: visible(image),
              loaded: image.complete && image.naturalWidth > 120,
              scheme: (image.currentSrc || image.src).split(':')[0]
            }))
          })),
        editor: editor?.id || (editor?.hasAttribute('data-composer-markdown') ? 'composer-markdown' : null),
        editorCandidates: [...document.querySelectorAll('textarea, [contenteditable="true"]')].map((node) => ({
          tag: node.tagName,
          id: node.id || null,
          role: node.getAttribute('role'),
          name: node.getAttribute('name'),
          testId: node.getAttribute('data-testid'),
          dataAttributes: node.getAttributeNames().filter((name) => name.startsWith('data-')),
          supported: node === editor,
          visible: visible(node),
          form: Boolean(node.closest('form'))
        })),
        width: innerWidth,
        bodyTextLength: document.body?.innerText.length ?? 0,
        turnSignals,
        imageSignals: location.pathname.startsWith('/c/') ? [...document.querySelectorAll('main img')].slice(0, 12).map((node) => ({
          width: node.naturalWidth, height: node.naturalHeight,
          scope: scopeShape(node)
        })) : [],
        longText: location.pathname.startsWith('/c/') ? [...document.querySelectorAll('main div, main p')].filter((node) =>
          node.innerText?.length > 400 && ![...node.children].some((child) => child.innerText?.length > 400)
        ).slice(0, 10).map(scopeShape) : [],
        actions: location.pathname.startsWith('/c/') ? [...document.querySelectorAll('main button')].filter(visible).slice(0, 24).map((node) => ({
          label: node.getAttribute('aria-label'), test: node.getAttribute('data-testid'),
          title: node.title, text: node.textContent?.trim().length < 40 ? node.textContent.trim() : null
        })) : [],
        accessChallenge: Boolean(document.querySelector('#challenge-running, #challenge-form, [id^="cf-chl-"]')),
        accountMenu: Boolean(document.querySelector('[data-testid="profile-button"], [data-testid="user-menu"]')),
        fileControls: [...document.querySelectorAll('input[type="file"]')].map((node) => ({
          id: node.id || null,
          accept: node.accept,
          form: Boolean(node.closest('form')),
          capture: node.hasAttribute('capture'),
          directory: node.hasAttribute('webkitdirectory'),
          dataAttributes: node.getAttributeNames().filter((name) => name.startsWith('data-'))
        })),
        photoInput: Boolean(fileInput()),
        guestComposer: signInRequired(),
        modal: [...document.querySelectorAll('dialog[open], [role="dialog"]')].some(visible),
        existingDraft: Boolean(editor && (content(editor).trim() || hasAttachments())),
        previousPromptMatches: isPreviousPrompt(editor, previous),
        attachmentsPresent: hasAttachments()
      };
    },
    async submissionDiagnostic(prompt, name, size, sha256) {
      const editor = composer();
      const form = editor?.closest('form');
      return {
        textMatches: Boolean(editor && normalized(content(editor)) === normalized(prompt)),
        matchingLocalPreview: form ? await Promise.all(localPreviews(form).map((node) => matchesLocalPreview(node.src, size, sha256))) : [],
        files: [...(form?.querySelectorAll('input[type="file"]') ?? [])].flatMap((input) =>
          [...input.files].map((file) => ({ matches: file.name === name && file.size === size }))),
        previews: [...(form?.querySelectorAll('img, [data-testid*="attachment"], [data-testid*="file"], [data-testid*="upload"], [aria-label*="Eliminar"], [aria-label*="Remove"]') ?? [])].filter(visible).map((node) => ({
          tag: node.tagName,
          role: node.getAttribute('role'),
          matchesName: [node.title, node.getAttribute('alt'), node.getAttribute('aria-label'), node.innerText?.trim()].includes(name),
          dataAttributes: node.getAttributeNames().filter((attribute) => attribute.startsWith('data-')),
          parentAttributes: node.parentElement.getAttributeNames().filter((attribute) => attribute.startsWith('data-')),
          localPreview: node instanceof HTMLImageElement && /^(blob:|data:)/.test(node.src)
        })).slice(0, 12),
        buttons: [...(form?.querySelectorAll('button[type="submit"], button[data-testid="send-button"], button[data-composer-submit]') ?? [])].filter(visible).map((button) => ({
          testId: button.dataset.testid ?? null,
          submitMarker: button.hasAttribute('data-composer-submit'),
          label: button.getAttribute('aria-label'),
          disabled: button.matches(':disabled,[aria-disabled="true"]'),
          visualDisable: button.getAttribute('data-visually-disabled')
        }))
      };
    },
    async readyToSend(prompt, name, size, sha256) {
      return Boolean(await sendControl(prompt, name, size, sha256));
    },
    async sendOnce(prompt, name, size, sha256) {
      const button = await sendControl(prompt, name, size, sha256);
      if (!button || window.__openimgRustSendDispatched) return false;
      window.__openimgRustSendDispatched = true;
      button.click();
      return true;
    },
    inspect(prompt, previous) {
      if (allowed() && signInRequired()) return 'sign-in';
      const editor = composer();
      if (!allowed() || !editor?.getClientRects().length) return 'waiting';
      if (hasAttachments()) return 'occupied';
      if (content(editor).trim() && normalized(content(editor)) !== normalized(prompt)) {
        if (!isPreviousPrompt(editor, previous) || window.__openimgClearedPreviousDraft === editor) return 'occupied';
        clearText(editor);
        window.__openimgClearedPreviousDraft = editor;
        return content(editor).trim() ? 'occupied' : 'cleared';
      }
      if (fileInput()) return 'ready';
      const menus = [...(editor.closest('form')?.querySelectorAll(
        'button[data-testid="composer-plus-btn"][aria-haspopup="menu"]:not(:disabled)'
      ) ?? [])].filter((button) => button.getClientRects().length && button.getAttribute('aria-expanded') !== 'true');
      if (menus.length === 1 && window.__openimgRustOpenedAttachmentMenu !== menus[0]) {
        window.__openimgRustOpenedAttachmentMenu = menus[0];
        menus[0].click();
      }
      return 'waiting';
    },
    armAttachment(prompt) {
      const input = fileInput();
      const editor = composer();
      if (!allowed() || signInRequired() || !input || !editor || hasAttachments() ||
          (content(editor).trim() && normalized(content(editor)) !== normalized(prompt))) return null;
      window.__openimgRustAttachment = null;
      input.addEventListener('change', (event) => {
        const files = event.target.files;
        if (files.length === 1) window.__openimgRustAttachment = { name: files[0].name, size: files[0].size };
      }, { capture: true, once: true });
      return input;
    },
    insertPrompt(prompt, name, size) {
      const element = composer();
      if (!allowed() || !element) return 'composer unavailable';
      if (signInRequired()) return 'sign-in';
      if (content(element).trim() && normalized(content(element)) !== normalized(prompt)) return 'composer was edited';
      const attached = window.__openimgRustAttachment ?? fileInput()?.files?.[0];
      delete window.__openimgRustAttachment;
      if (attached?.name !== name || attached.size !== size) return 'file input did not confirm the original';
      if (normalized(content(element)) === normalized(prompt)) return 'prepared';
      element.focus();
      if (element.isContentEditable) {
        document.execCommand('insertText', false, prompt);
      } else if (element instanceof HTMLTextAreaElement) {
        Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(element, prompt);
        element.dispatchEvent(new InputEvent('input', { bubbles: true, inputType: 'insertText', data: prompt }));
      } else {
        return 'unsupported composer';
      }
      return normalized(content(element)) === normalized(prompt) ? 'prepared' : 'prompt verification failed';
    }
  };
}
