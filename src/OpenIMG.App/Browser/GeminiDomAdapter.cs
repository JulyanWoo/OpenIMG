namespace OpenIMG.App.Browser;

public static class GeminiDomAdapter
{
    // JavaScript helper script injected into the page to find elements reliably
    public const string HelperScript = @"
window.__openimg = {
    findComposer: function() {
        var el = document.querySelector('rich-textarea div[contenteditable=""true""]') ||
                 document.querySelector('.ql-editor[contenteditable=""true""]') ||
                 document.querySelector('div[contenteditable=""true""][role=""textbox""]') ||
                 document.querySelector('div[contenteditable=""true""][aria-label*=""prompt"" i]') ||
                 document.querySelector('div[contenteditable=""true""][aria-label*=""pregunta"" i]') ||
                 document.querySelector('div[contenteditable=""true""][aria-label*=""escribe"" i]') ||
                 document.querySelector('div[contenteditable=""true""][aria-label*=""mensaje"" i]') ||
                 document.querySelector('div[contenteditable=""true""][data-placeholder]') ||
                 document.querySelector('textarea[aria-label*=""prompt"" i]') ||
                 document.querySelector('textarea[aria-label*=""pregunta"" i]') ||
                 document.querySelector('textarea') ||
                 document.querySelector('div[contenteditable=""true""]');
        return el;
    },

    findSendButton: function() {
        // Strategy 1: button with aria-label send
        var btn = document.querySelector('button[aria-label*=""send"" i]') ||
                  document.querySelector('button[aria-label*=""enviar"" i]') ||
                  document.querySelector('button.send-button') ||
                  document.querySelector('button[mattooltip*=""send"" i]') ||
                  document.querySelector('button[data-test-id=""send-button""]');
        if (btn) return btn;

        // Strategy 2: Button inside or near composer with send icon
        var composer = window.__openimg.findComposer();
        if (composer) {
            var parent = composer.closest('form') || composer.closest('.input-area') || composer.parentElement?.parentElement;
            if (parent) {
                var buttons = parent.querySelectorAll('button');
                for (var i = 0; i < buttons.length; i++) {
                    var label = buttons[i].getAttribute('aria-label') || buttons[i].innerText || '';
                    if (label.toLowerCase().includes('send') || label.toLowerCase().includes('enviar') || buttons[i].querySelector('mat-icon, svg')) {
                        return buttons[i];
                    }
                }
            }
        }
        return null;
    },

    findNewChatButton: function() {
        var direct = document.querySelector('a[aria-label*=""new chat"" i]') ||
               document.querySelector('button[aria-label*=""new chat"" i]') ||
               document.querySelector('button[aria-label*=""nuevo chat"" i]') ||
               document.querySelector('div[role=""button""][aria-label*=""new chat"" i]') ||
               document.querySelector('[data-test-id=""new-chat-button""]');
        if (direct) return direct;

        // Gemini has changed the new-chat control between releases: some
        // builds expose only visible text inside a generic role/button node.
        var candidates = document.querySelectorAll('button, a, [role=""button""], [role=""link""]');
        for (var i = 0; i < candidates.length; i++) {
            var el = candidates[i];
            var label = ((el.getAttribute('aria-label') || '') + ' ' +
                         (el.getAttribute('title') || '') + ' ' +
                         (el.innerText || el.textContent || '')).trim().toLowerCase();
            if ((label.includes('new chat') || label.includes('nuevo chat') ||
                 label.includes('new conversation') || label.includes('nueva conversación')) &&
                !label.includes('history') && !label.includes('historial')) {
                return el;
            }
        }
        return null;
    },

    findFileInput: function() {
        var input = document.querySelector('input[type=""file""]');
        if (input) return input;

        function searchShadow(node) {
            if (!node) return null;
            if (node.shadowRoot) {
                var found = node.shadowRoot.querySelector('input[type=""file""]');
                if (found) return found;
                for (var i = 0; i < node.shadowRoot.children.length; i++) {
                    var f = searchShadow(node.shadowRoot.children[i]);
                    if (f) return f;
                }
            }
            if (node.children) {
                for (var j = 0; j < node.children.length; j++) {
                    var f2 = searchShadow(node.children[j]);
                    if (f2) return f2;
                }
            }
            return null;
        }

        return searchShadow(document.body);
    },

    findUploadButton: function() {
        var btn = document.querySelector('button[aria-label*=""cargas"" i]') ||
                  document.querySelector('button[aria-label*=""herramientas"" i]') ||
                  document.querySelector('button[aria-label*=""tools"" i]') ||
                  document.querySelector('button[aria-label*=""upload"" i]') ||
                  document.querySelector('button[aria-label*=""adjuntar"" i]') ||
                  document.querySelector('button[aria-label*=""subir"" i]') ||
                  document.querySelector('button[aria-label*=""añadir"" i]') ||
                  document.querySelector('button[aria-label*=""agregar"" i]') ||
                  document.querySelector('button[aria-label*=""add"" i]') ||
                  document.querySelector('button[aria-label*=""attach"" i]') ||
                  document.querySelector('button[aria-label*=""image"" i]') ||
                  document.querySelector('button[aria-label*=""imagen"" i]') ||
                  document.querySelector('button[aria-label*=""file"" i]') ||
                  document.querySelector('button[aria-label*=""archivo"" i]') ||
                  document.querySelector('button[aria-label*=""photo"" i]') ||
                  document.querySelector('button[aria-label*=""foto"" i]') ||
                  document.querySelector('button[data-test-id*=""upload"" i]') ||
                  document.querySelector('button[data-test-id*=""attachment"" i]') ||
                  document.querySelector('[data-test-id=""upload-media-button""]');
        if (btn) return btn;

        var composer = window.__openimg.findComposer();
        if (composer) {
            var container = composer.closest('form') || composer.closest('.input-area') || composer.closest('input-area-v2') || composer.parentElement?.parentElement;
            if (container) {
                var buttons = container.querySelectorAll('button, [role=""button""]');
                var sendBtn = window.__openimg.findSendButton();
                for (var i = 0; i < buttons.length; i++) {
                    var label = ((buttons[i].getAttribute('aria-label') || '') + ' ' +
                                 (buttons[i].innerText || buttons[i].textContent || '')).toLowerCase();
                    var isUploadControl = label.includes('cargas') || label.includes('herramientas') ||
                                          label.includes('tools') || label.includes('upload') ||
                                          label.includes('subir') || label.includes('adjuntar') ||
                                          label.includes('attach') || label.includes('archivo') ||
                                          label.includes('file');
                    var isVoiceControl = label.includes('dictar') || label.includes('micrófono') ||
                                         label.includes('microphone') || label.includes('voice');
                    if (buttons[i] !== sendBtn && !buttons[i].disabled && isUploadControl && !isVoiceControl) {
                        return buttons[i];
                    }
                }
            }
        }
        return null;
    },

    getUploadDebugInfo: function() {
        var composer = window.__openimg.findComposer();
        var uploadBtn = window.__openimg.findUploadButton();
        var fileInput = window.__openimg.findFileInput();
        var buttons = [];
        if (composer) {
            var container = composer.closest('form') || composer.closest('.input-area') || composer.closest('input-area-v2') || composer.parentElement?.parentElement?.parentElement;
            if (container) {
                var btnEls = container.querySelectorAll('button, [role=""button""]');
                for (var i = 0; i < btnEls.length; i++) {
                    buttons.push({
                        tag: btnEls[i].tagName,
                        aria: btnEls[i].getAttribute('aria-label') || '',
                        role: btnEls[i].getAttribute('role') || '',
                        text: (btnEls[i].innerText || btnEls[i].textContent || '').trim().substring(0, 30),
                        id: btnEls[i].id || '',
                        cls: (btnEls[i].className || '').substring(0, 50)
                    });
                }
            }
        }
        return JSON.stringify({
            composerFound: !!composer,
            uploadBtnFound: !!uploadBtn,
            uploadBtnAria: uploadBtn ? uploadBtn.getAttribute('aria-label') : null,
            fileInputFound: !!fileInput,
            buttonsCount: buttons.length,
            buttons: buttons
        });
    },

    clickUploadMenuItem: function() {
        var menuItems = document.querySelectorAll('[role=""menuitem""], .mat-menu-item, button[mat-menu-item], .menu-item');
        for (var i = 0; i < menuItems.length; i++) {
            var txt = ((menuItems[i].innerText || '') + ' ' + (menuItems[i].getAttribute('aria-label') || '')).toLowerCase();
            if (txt.includes('subir') || txt.includes('upload') || txt.includes('archivo') || txt.includes('file') || txt.includes('computer') || txt.includes('ordenador') || txt.includes('dispositivo') || txt.includes('device')) {
                menuItems[i].click();
                return true;
            }
        }
        return false;
    },

    checkCompatibility: function() {
        var pageLoaded = document.readyState === 'complete';
        var hasComposer = !!window.__openimg.findComposer();
        var hasSend = !!window.__openimg.findSendButton();
        var hasNewChat = !!window.__openimg.findNewChatButton();
        var hasUpload = !!(window.__openimg.findFileInput() || window.__openimg.findUploadButton());
        var hasResponses = !!document.querySelector('.model-response, [data-test-id=""model-response""], message-content, .response-container');
        var isAuthenticated = !document.querySelector('a[href*=""accounts.google.com/signin"" i], button[aria-label*=""sign in"" i], a[aria-label*=""iniciar sesión"" i]');
        var isBlocked = window.__openimg.detectBlockingOrCaptcha();

        return {
            pageLoaded: pageLoaded,
            authenticated: isAuthenticated,
            composerFound: hasComposer,
            attachmentControlFound: hasUpload,
            sendControlFound: hasSend,
            newChatAvailable: hasNewChat,
            responseContainerDetected: hasResponses,
            generatedImageDetectionAvailable: true,
            downloadMechanismDetected: true,
            usageLimitDetected: isBlocked,
            blockingStateDetected: isBlocked
        };
    },

    setComposerText: function(text) {
        var el = window.__openimg.findComposer();
        if (!el) return false;

        el.focus();
        if (el.tagName.toLowerCase() === 'textarea' || el.tagName.toLowerCase() === 'input') {
            el.value = text;
            el.dispatchEvent(new Event('input', { bubbles: true }));
            el.dispatchEvent(new Event('change', { bubbles: true }));
            return true;
        }

        try {
            var sel = window.getSelection();
            var range = document.createRange();
            range.selectNodeContents(el);
            sel.removeAllRanges();
            sel.addRange(range);

            var executed = document.execCommand('insertText', false, text);
            if (!executed || !el.innerText || el.innerText.trim().length === 0) {
                var p = el.querySelector('p');
                if (!p) {
                    el.innerHTML = '<p>' + text.replace(/\n/g, '<br>') + '</p>';
                } else {
                    p.textContent = text;
                }
            }
        } catch (e) {
            el.innerHTML = '<p>' + text.replace(/\n/g, '<br>') + '</p>';
        }

        el.dispatchEvent(new InputEvent('input', { bubbles: true, cancelable: true, inputType: 'insertText', data: text }));
        el.dispatchEvent(new Event('input', { bubbles: true }));
        el.dispatchEvent(new Event('change', { bubbles: true }));
        return true;
    },

    clickSend: function() {
        var btn = window.__openimg.findSendButton();
        if (btn) {
            btn.click();
        }

        var composer = window.__openimg.findComposer();
        if (composer) {
            composer.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', code: 'Enter', keyCode: 13, which: 13, bubbles: true }));
            composer.dispatchEvent(new KeyboardEvent('keyup', { key: 'Enter', code: 'Enter', keyCode: 13, which: 13, bubbles: true }));
            return true;
        }
        return !!btn;
    },

    getAssistantResponseCount: function() {
        var responses = document.querySelectorAll('.model-response, [data-test-id=""model-response""], message-content, .response-container, [role=""article""]');
        if (responses.length === 0) {
            responses = document.querySelectorAll('.markdown, pre, [data-message-author-role=""model""]');
        }
        return responses.length;
    },

    getLatestTextResponse: function() {
        var responses = document.querySelectorAll('.model-response, [data-test-id=""model-response""], message-content, .response-container, [role=""article""]');
        if (responses.length === 0) {
            responses = document.querySelectorAll('.markdown, pre, [data-message-author-role=""model""]');
        }
        if (responses.length > 0) {
            var latest = responses[responses.length - 1];
            return latest.innerText || latest.textContent || '';
        }
        return '';
    },

    getGeneratedImageCount: function() {
        var images = document.querySelectorAll(
            '.model-response img, [data-test-id=""model-response""] img, ' +
            '[data-message-author-role=""model""] img, message-content img, .response-container img, ' +
            '.generated-image img, generated-image img, image-generation img, ' +
            '[data-test-id*=""generated-image"" i] img, img[alt*=""generated"" i], img[alt*=""generada"" i]');
        var count = 0;
        for (var i = 0; i < images.length; i++) {
            var image = images[i];
            var src = image.currentSrc || image.src || '';
            var alt = (image.alt || '').toLowerCase();
            var width = image.naturalWidth || image.width || 0;
            var height = image.naturalHeight || image.height || 0;
            var visible = image.getClientRects().length > 0;
            var isUploadedPreview = alt.includes('subida') || alt.includes('uploaded') ||
                                    alt.includes('vista previa') || alt.includes('preview');
            if (src && visible && width >= 256 && height >= 256 && !isUploadedPreview) {
                count++;
            }
        }
        return count;
    },

    findLatestGeneratedImage: function() {
        var images = document.querySelectorAll(
            '.model-response img, [data-test-id=""model-response""] img, ' +
            '[data-message-author-role=""model""] img, message-content img, .response-container img, ' +
            '.generated-image img, generated-image img, image-generation img, ' +
            '[data-test-id*=""generated-image"" i] img, img[alt*=""generated"" i], img[alt*=""generada"" i]');

        for (var i = images.length - 1; i >= 0; i--) {
            var image = images[i];
            var src = image.currentSrc || image.src || '';
            var alt = (image.alt || '').toLowerCase();
            var width = image.naturalWidth || image.width || 0;
            var height = image.naturalHeight || image.height || 0;
            var visible = image.getClientRects().length > 0;
            var isUploadedPreview = alt.includes('subida') || alt.includes('uploaded') ||
                                    alt.includes('vista previa') || alt.includes('preview');

            if (src && visible && width >= 256 && height >= 256 && !isUploadedPreview) {
                return image;
            }
        }
        return null;
    },

    findScopedGeneratedImage: function(minResponseIndex, minImageIndex) {
        var responses = document.querySelectorAll('.model-response, [data-test-id=""model-response""], message-content, .response-container, [role=""article""]');
        if (responses.length === 0) {
            responses = document.querySelectorAll('.markdown, pre, [data-message-author-role=""model""]');
        }
        if (responses.length > minResponseIndex) {
            for (var r = responses.length - 1; r >= minResponseIndex; r--) {
                var respImgs = responses[r].querySelectorAll('img');
                for (var i = respImgs.length - 1; i >= 0; i--) {
                    var img = respImgs[i];
                    var src = img.currentSrc || img.src || '';
                    var alt = (img.alt || '').toLowerCase();
                    var width = img.naturalWidth || img.width || 0;
                    var height = img.naturalHeight || img.height || 0;
                    var visible = img.getClientRects().length > 0;
                    var isUploadedPreview = alt.includes('subida') || alt.includes('uploaded') ||
                                            alt.includes('vista previa') || alt.includes('preview');
                    if (src && visible && width >= 256 && height >= 256 && !isUploadedPreview) {
                        return img;
                    }
                }
            }
        }

        var allImages = document.querySelectorAll(
            '.model-response img, [data-test-id=""model-response""] img, ' +
            '[data-message-author-role=""model""] img, message-content img, .response-container img, ' +
            '.generated-image img, generated-image img, image-generation img, ' +
            '[data-test-id*=""generated-image"" i] img, img[alt*=""generated"" i], img[alt*=""generada"" i]');

        var targetIndex = 0;
        for (var j = 0; j < allImages.length; j++) {
            var img2 = allImages[j];
            var src2 = img2.currentSrc || img2.src || '';
            var alt2 = (img2.alt || '').toLowerCase();
            var width2 = img2.naturalWidth || img2.width || 0;
            var height2 = img2.naturalHeight || img2.height || 0;
            var visible2 = img2.getClientRects().length > 0;
            var isUploadedPreview2 = alt2.includes('subida') || alt2.includes('uploaded') ||
                                    alt2.includes('vista previa') || alt2.includes('preview');
            if (src2 && visible2 && width2 >= 256 && height2 >= 256 && !isUploadedPreview2) {
                targetIndex++;
                if (targetIndex > minImageIndex) {
                    return img2;
                }
            }
        }
        return null;
    },

    getLatestGeneratedImageSrc: function() {
        var image = window.__openimg.findLatestGeneratedImage();
        return image ? (image.currentSrc || image.src || '') : '';
    },

    getScopedGeneratedImageSrc: function(minResponseIndex, minImageIndex) {
        var image = window.__openimg.findScopedGeneratedImage(minResponseIndex, minImageIndex);
        return image ? (image.currentSrc || image.src || '') : '';
    },

    getAttachmentCount: function() {
        var selectors = [
            '.attachment-preview',
            '[data-test-id*=""attachment""]',
            '[data-test-id*=""file-chip""]',
            '[data-test-id*=""file-attachment""]',
            'uploader-file-preview',
            '.file-preview',
            '.image-preview',
            '.thumbnail-preview',
            '.file-thumbnail',
            '.attachment-card',
            '.file-chip',
            'mat-chip',
            'selected-file'
        ];

        var found = [];
        for (var i = 0; i < selectors.length; i++) {
            var els = document.querySelectorAll(selectors[i]);
            for (var j = 0; j < els.length; j++) {
                var el = els[j];
                if ((el.offsetWidth > 0 || el.offsetHeight > 0 || el.getClientRects().length > 0) && !found.includes(el)) {
                    found.push(el);
                }
            }
        }

        var composer = window.__openimg.findComposer();
        if (composer) {
            var container = composer.closest('form') || composer.closest('.input-area') || composer.closest('input-area-v2') || composer.parentElement?.parentElement?.parentElement;
            if (container) {
                var imgs = container.querySelectorAll('img');
                for (var k = 0; k < imgs.length; k++) {
                    var img = imgs[k];
                    // A preview image is normally a child of an attachment card already
                    // captured by the selectors above. It is visual content of that one
                    // attachment, not another attached source file.
                    if (!found.some(function(candidate) { return candidate === img || candidate.contains(img); }) && (!img.src.includes('googleusercontent.com') || (img.className || '').includes('attachment') || (img.className || '').includes('thumbnail'))) {
                        found.push(img);
                    }
                }
            }
        }

        // Gemini's preview markup may expose both an outer card and an inner
        // attachment element. Collapse nested matches so ownership checks count
        // physical attachments rather than DOM layers.
        var instances = [];
        for (var n = 0; n < found.length; n++) {
            var candidate = found[n];
            var nestedIndex = instances.findIndex(function(instance) {
                return instance.contains(candidate) || candidate.contains(instance);
            });
            if (nestedIndex < 0) {
                instances.push(candidate);
            } else if (candidate.contains(instances[nestedIndex])) {
                instances[nestedIndex] = candidate;
            }
        }
        return instances.length;
    },

    getAttachmentChips: function() {
        var selectors = [
            '.attachment-preview',
            '[data-test-id*=""attachment""]',
            '[data-test-id*=""file-chip""]',
            '[data-test-id*=""file-attachment""]',
            'uploader-file-preview',
            '.file-preview',
            '.image-preview',
            '.thumbnail-preview',
            '.file-thumbnail',
            '.attachment-card',
            '.file-chip',
            'mat-chip',
            'selected-file'
        ];

        var chips = [];
        for (var i = 0; i < selectors.length; i++) {
            var els = document.querySelectorAll(selectors[i]);
            for (var j = 0; j < els.length; j++) {
                var text = (els[j].innerText || els[j].textContent || '').trim();
                var aria = els[j].getAttribute('aria-label') || '';
                if (text || aria) {
                    chips.push(text ? text.substring(0, 80) : aria.substring(0, 80));
                }
            }
        }
        return chips;
    },

    clearAttachments: function() {
        var removeBtns = document.querySelectorAll('button[aria-label*=""remove"" i], button[aria-label*=""eliminar"" i], button[aria-label*=""quitar"" i], button[aria-label*=""delete"" i], .close-button, [data-test-id*=""remove""]');
        var clicked = 0;
        for (var i = 0; i < removeBtns.length; i++) {
            var btn = removeBtns[i];
            if (btn.offsetWidth > 0 || btn.offsetHeight > 0) {
                btn.click();
                clicked++;
            }
        }
        return clicked;
    },

    hasAttachmentPresent: function() {
        return window.__openimg.getAttachmentCount() > 0;
    },

    triggerImageDownload: function() {
        return window.__openimg.triggerScopedImageDownload(0, 0);
    },

    triggerScopedImageDownload: function(minResponseIndex, minImageIndex) {
        function isVisible(el) {
            return !!el && el.getClientRects().length > 0 && !el.disabled;
        }

        function findDownloadControl(root) {
            if (!root) return null;
            var controls = root.querySelectorAll('button, a[download], [role=""button""]');
            for (var i = controls.length - 1; i >= 0; i--) {
                var control = controls[i];
                var label = ((control.getAttribute('aria-label') || '') + ' ' +
                             (control.getAttribute('title') || '') + ' ' +
                             (control.getAttribute('data-test-id') || '') + ' ' +
                             (control.innerText || control.textContent || '')).toLowerCase();
                if (isVisible(control) &&
                    (control.hasAttribute('download') || label.includes('download') || label.includes('descargar'))) {
                    return control;
                }
            }
            return null;
        }

        var image = window.__openimg.findScopedGeneratedImage(minResponseIndex, minImageIndex);
        if (!image) return false;

        // Prefer control near scoped image
        var ancestor = image.parentElement;
        for (var depth = 0; ancestor && depth < 8; depth++, ancestor = ancestor.parentElement) {
            var nearby = findDownloadControl(ancestor);
            if (nearby) {
                nearby.click();
                return true;
            }
        }

        // Search newly added response container
        var responses = document.querySelectorAll('.model-response, [data-test-id=""model-response""], message-content, .response-container, [role=""article""]');
        if (responses.length > minResponseIndex) {
            var respCtrl = findDownloadControl(responses[responses.length - 1]);
            if (respCtrl) {
                respCtrl.click();
                return true;
            }
        }

        var dialog = document.querySelector('[role=""dialog""], mat-dialog-container, .cdk-overlay-container');
        var dialogButton = findDownloadControl(dialog);
        if (dialogButton) {
            dialogButton.click();
            return true;
        }

        if (isVisible(image)) {
            image.click();
        }
        return false;
    },

    fetchImageAsDataUrl: async function() {
        return await window.__openimg.fetchScopedImageAsDataUrl(0, 0);
    },

    fetchScopedImageAsDataUrl: async function(minResponseIndex, minImageIndex) {
        var img = window.__openimg.findScopedGeneratedImage(minResponseIndex, minImageIndex);
        var src = img ? (img.currentSrc || img.src) : window.__openimg.getScopedGeneratedImageSrc(minResponseIndex, minImageIndex);
        if (!src) return null;
        if (src.startsWith('data:image')) return src;

        try {
            var res = await fetch(src);
            if (res.ok) {
                var blob = await res.blob();
                return await new Promise(function(resolve) {
                    var reader = new FileReader();
                    reader.onloadend = function() { resolve(reader.result); };
                    reader.onerror = function() { resolve(null); };
                    reader.readAsDataURL(blob);
                });
            }
        } catch (e) { }

        if (img) {
            try {
                var canvas = document.createElement('canvas');
                canvas.width = img.naturalWidth || img.width;
                canvas.height = img.naturalHeight || img.height;
                var ctx = canvas.getContext('2d');
                ctx.drawImage(img, 0, 0);
                return canvas.toDataURL('image/png');
            } catch (e2) { }
        }

        return null;
    },

    detectBlockingOrCaptcha: function() {
        var bodyText = document.body.innerText.toLowerCase();
        if (bodyText.includes('recaptcha') ||
            bodyText.includes('unusual traffic') ||
            bodyText.includes('tráfico inusual') ||
            bodyText.includes('demasiadas solicitudes') ||
            bodyText.includes('too many requests') ||
            bodyText.includes('usage limit reached') ||
            bodyText.includes('límite de uso')) {
            return true;
        }
        return false;
    },

    getBrowserStateSnapshot: function() {
        return JSON.stringify({
            timestamp: new Date().toISOString(),
            responseCount: window.__openimg.getAssistantResponseCount(),
            imageCount: window.__openimg.getGeneratedImageCount(),
            attachmentCount: window.__openimg.getAttachmentCount(),
            attachmentChips: window.__openimg.getAttachmentChips(),
            composerPresent: !!window.__openimg.findComposer(),
            sendButtonPresent: !!window.__openimg.findSendButton(),
            isBlocked: window.__openimg.detectBlockingOrCaptcha()
        });
    }
};
";
}
