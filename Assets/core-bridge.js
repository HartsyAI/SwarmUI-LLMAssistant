/**
 * The one place the extension's front end touches SwarmUI core through something that is not a documented hook.
 * Core's JS offers callback lists for session-ready, backends-revised and parameter-build events (all used directly where needed),
 * but none for "an image was generated". Until it does (see docs/UPSTREAM-PROPOSALS.md), this wraps core's global once and fans
 * the call out to any number of listeners, each failure-isolated so a listener can never break the Generate tab. Opening core's
 * backends page goes through here too.
 */
class LLMACoreBridge {

    constructor() {
        /** Listeners for generated images, each (image, metadata, batchId) => void. */
        this.imageListeners = [];
        /** Whether core's gotImageResult has been wrapped. */
        this.imageHooked = false;
    }

    /** Opens core's Server tab on its Backends page by clicking core's own tab buttons (core has no call for it). Does nothing for a user who is not shown that tab. */
    openServerBackends() {
        document.getElementById('servertabbutton')?.click();
        document.getElementById('serverbackendstabbutton')?.click();
    }

    /** Link to the owner of each setting. Core's permission helper is permissive before it has loaded. */
    renderSettingsLinks() {
        let host = document.getElementById('llma-core-settings-links');
        if (!host) {
            return;
        }
        host.replaceChildren();
        host.hidden = true;
        if (typeof permissions == 'undefined' || !permissions.hasLoaded) {
            return;
        }
        let heading = document.createElement('h6');
        heading.textContent = translate('SwarmUI settings');
        host.appendChild(heading);
        let destinations = [
            {
                id: 'api-keys', label: translate('API keys'), title: translate('User > User Info > API Keys'),
                tab: 'usersettingstabbutton', page: 'userinfotabbutton', target: 'api_keys_table',
                allowed: () => permissions.hasPermission('user_tab,read_user_settings,edit_user_settings')
            },
            {
                id: 'backends', label: translate('Server backends'), title: translate('Server > Backends'),
                tab: 'servertabbutton', page: 'serverbackendstabbutton',
                allowed: () => permissions.hasPermission('view_server_tab,view_backends_list')
                    && (permissions.hasPermission('add_remove_backends') || permissions.hasPermission('edit_backends'))
            },
            {
                id: 'appearance', label: translate('Theme & appearance'), title: translate('User > User Settings > Theme'),
                tab: 'usersettingstabbutton', page: 'userconfigtabbutton', target: 'usersettings_ui.theme',
                allowed: () => permissions.hasPermission('user_tab,read_user_settings,edit_user_settings')
            }
        ];
        for (let item of destinations) {
            let available = () => permissions.hasLoaded && item.allowed() && document.getElementById(item.tab)
                && document.getElementById(item.page) && (item.id != 'api-keys' || document.getElementById(item.target));
            if (!available()) {
                continue;
            }
            let button = document.createElement('button');
            button.type = 'button';
            button.className = 'basic-button llma-core-settings-link';
            button.dataset.destination = item.id;
            button.textContent = item.label;
            button.title = item.title;
            button.addEventListener('click', () => {
                if (!available()) {
                    this.renderSettingsLinks();
                    return;
                }
                if (!llmaCloseSettings()) {
                    return;
                }
                if (item.id == 'backends') {
                    this.openServerBackends();
                }
                else {
                    document.getElementById(item.tab).click();
                    document.getElementById(item.page).click();
                }
                document.getElementById(item.page).focus({ preventScroll: true });
                if (item.target) {
                    requestAnimationFrame(() => {
                        let target = document.getElementById(item.target);
                        if (target) {
                            (target.closest('.card') || target).scrollIntoView({ block: 'start' });
                        }
                    });
                }
            });
            host.append(button);
        }
        host.hidden = !host.querySelector('button');
    }

    /** Calls the listener whenever core shows a newly generated image. Safe to call early: it retries until core's function exists. */
    onImageGenerated(listener) {
        this.imageListeners.push(listener);
        this.hookImageResult();
    }

    /** Wraps core's global gotImageResult once. Returns whether the hook is in place. */
    hookImageResult() {
        if (this.imageHooked) {
            return true;
        }
        if (typeof window == 'undefined' || typeof window.gotImageResult != 'function') {
            return false;
        }
        let original = window.gotImageResult;
        let bridge = this;
        window.gotImageResult = function (image, metadata, batchId) {
            let result = original.apply(this, arguments);
            for (let listener of bridge.imageListeners) {
                try {
                    listener(image, metadata, batchId);
                }
                catch (e) {
                    console.warn('[LLMAssistant] image listener error:', e);
                }
            }
            return result;
        };
        this.imageHooked = true;
        return true;
    }
}

let llmaCoreBridge = new LLMACoreBridge();
