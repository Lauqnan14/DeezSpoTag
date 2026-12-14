// DeezSpoTag Default Theme
// Simple theme initialization for the default dark purple theme

const availableThemes = ['blue', 'purple', 'green', 'orange', 'red', 'teal', 'indigo', 'pink', 'amoled-white', 'amoled-red', 'amoled-yellow', 'amoled-blue', 'amoled-neon', 'amoled-green', 'amoled-purple', 'amoled-inverse'];
const themeDisplayNames = {
    blue: 'Blue',
    purple: 'Purple',
    green: 'Green',
    orange: 'Orange',
    red: 'Red',
    teal: 'Teal',
    indigo: 'Indigo',
    pink: 'Pink',
    'amoled-white': 'AMOLED White',
    'amoled-red': 'AMOLED Red',
    'amoled-yellow': 'AMOLED Yellow',
    'amoled-blue': 'AMOLED Blue',
    'amoled-neon': 'AMOLED Neon',
    'amoled-green': 'AMOLED Green',
    'amoled-purple': 'AMOLED Purple',
    'amoled-inverse': 'AMOLED Inverse'
};

document.addEventListener('DOMContentLoaded', () => {
    const savedTheme = getStoredTheme();
    wireThemePicker();

    // Initialize theme variables
    initializeTheme(savedTheme);

    // Re-apply the pre-paint glass state (idempotent) and sync the toggle.
    applyFuturisticGlass(getStoredFuturisticGlass());

    console.log(`DeezSpoTag theme initialized: ${savedTheme}`);
});

function updateMetaThemeColor() {
    let metaTheme = document.querySelector('meta[name="theme-color"]');
    if (!metaTheme) {
        metaTheme = document.createElement('meta');
        metaTheme.name = 'theme-color';
        document.head.appendChild(metaTheme);
    }

    const root = document.documentElement;
    const themeColor = getComputedStyle(root).getPropertyValue('--primary-color').trim() || '#9c27b0';
    metaTheme.content = themeColor;
}

function initializeTheme(theme) {
    const root = document.documentElement;
    const primaryColor = getComputedStyle(root).getPropertyValue('--primary-color').trim();

    if (!primaryColor) {
        console.warn('Theme variables not loaded properly');
    }

    updateMetaThemeColor();

    globalThis.dispatchEvent(new CustomEvent('themeInitialized', {
        detail: { theme, themeName: formatThemeName(theme) }
    }));
}

function getStoredTheme() {
    const prefs = globalThis.__userPrefsData;
    const preferred = prefs && typeof prefs.theme === 'string' ? prefs.theme : '';
    if (preferred && availableThemes.includes(preferred)) {
        return preferred;
    }
    return 'blue';
}

function persistThemePreference(theme) {
    if (!availableThemes.includes(theme)) {
        return;
    }

    const prefs = (globalThis.__userPrefsData && typeof globalThis.__userPrefsData === 'object')
        ? globalThis.__userPrefsData
        : {};

    prefs.theme = theme;
    globalThis.__userPrefsData = prefs;

    if (globalThis.UserPrefs) {
        globalThis.UserPrefs.set('theme', theme);
    }
}

function getStoredFuturisticGlass() {
    // Enabled by default (matching the DTO default): only an explicit
    // opt-out persisted by the toggle turns it off.
    const prefs = globalThis.__userPrefsData;
    return !(prefs && prefs.futuristicGlassEnabled === false);
}

function persistFuturisticGlassPreference(enabled) {
    const value = enabled === true;
    const prefs = (globalThis.__userPrefsData && typeof globalThis.__userPrefsData === 'object')
        ? globalThis.__userPrefsData
        : {};

    prefs.futuristicGlassEnabled = value;
    globalThis.__userPrefsData = prefs;

    if (globalThis.UserPrefs) {
        globalThis.UserPrefs.set('futuristicGlassEnabled', value);
    }
}

function applyFuturisticGlass(enabled) {
    const root = document.documentElement;
    const on = enabled === true;
    root.classList.toggle('glass-futuristic', on);
    if (on) {
        root.dataset.glass = 'futuristic';
    } else {
        delete root.dataset.glass;
    }
    syncFuturisticGlassToggle();
}

function setFuturisticGlassEnabled(enabled) {
    const on = enabled === true;
    persistFuturisticGlassPreference(on);
    applyFuturisticGlass(on);
    globalThis.dispatchEvent(new CustomEvent('futuristicGlassChanged', {
        detail: { enabled: on }
    }));
}

function applyTheme(theme) {
    const className = `theme-${theme}`;
    const root = document.documentElement;

    availableThemes.forEach(name => {
        root.classList.remove(`theme-${name}`);
        document.body?.classList.remove(`theme-${name}`);
    });

    root.classList.add(className);
    document.body?.classList.add(className);
    root.dataset.theme = theme;
    if (document.body) {
        document.body.dataset.theme = theme;
    }
    updateMetaThemeColor();
    syncThemePicker(theme);

    globalThis.dispatchEvent(new CustomEvent('themeChanged', {
        detail: { theme, themeName: formatThemeName(theme) }
    }));
}

function formatThemeName(theme) {
    return themeDisplayNames[theme] || theme.charAt(0).toUpperCase() + theme.slice(1);
}

function wireThemePicker() {
    const menu = document.getElementById('themePickerMenu');
    const toggle = document.getElementById('themePickerToggle');
    const panel = document.getElementById('themePickerPanel');

    const setPickerOpen = (open) => {
        if (!toggle || !panel) {
            return;
        }
        panel.hidden = !open;
        toggle.setAttribute('aria-expanded', open ? 'true' : 'false');
        menu?.classList.toggle('is-open', open);
    };

    if (toggle && panel) {
        setPickerOpen(false);

        toggle.addEventListener('click', (event) => {
            event.preventDefault();
            event.stopPropagation();
            setPickerOpen(panel.hidden);
        });

        panel.addEventListener('click', (event) => {
            event.stopPropagation();
        });

        document.addEventListener('click', (event) => {
            if (!menu || menu.contains(event.target)) {
                return;
            }
            setPickerOpen(false);
        });

        document.addEventListener('keydown', (event) => {
            if (event.key === 'Escape') {
                setPickerOpen(false);
            }
        });
    }

    document.querySelectorAll('.theme-swatch').forEach((swatch) => {
        swatch.addEventListener('click', () => {
            const theme = swatch.dataset.theme;
            if (!theme) {
                return;
            }
            persistThemePreference(theme);
            applyTheme(theme);
            setPickerOpen(false);
        });
    });

    const glassToggle = document.getElementById('futuristicGlassToggle');
    if (glassToggle) {
        glassToggle.addEventListener('change', () => {
            setFuturisticGlassEnabled(glassToggle.checked === true);
        });
    }

    syncThemePicker(getStoredTheme());
    syncFuturisticGlassToggle();
}

function syncThemePicker(theme) {
    document.querySelectorAll('.theme-swatch').forEach((swatch) => {
        const isActive = swatch.dataset.theme === theme;
        swatch.classList.toggle('active', isActive);
        swatch.setAttribute('aria-pressed', isActive ? 'true' : 'false');
    });
}

function syncFuturisticGlassToggle() {
    const glassToggle = document.getElementById('futuristicGlassToggle');
    if (glassToggle) {
        glassToggle.checked = getStoredFuturisticGlass();
    }
}

// Export for compatibility with existing code
if (typeof module !== 'undefined' && module.exports) {
    module.exports = {
        getCurrentTheme: () => getStoredTheme(),
        getAvailableThemes: () => availableThemes.reduce((acc, name) => {
            acc[name] = formatThemeName(name);
            return acc;
        }, {}),
        setTheme: (theme) => {
            if (!availableThemes.includes(theme)) {
                return;
            }
            persistThemePreference(theme);
            applyTheme(theme);
        },
        getFuturisticGlassEnabled: () => getStoredFuturisticGlass(),
        setFuturisticGlassEnabled: (enabled) => setFuturisticGlassEnabled(enabled)
    };
}

globalThis.ThemeManager = {
    getCurrentTheme: () => getStoredTheme(),
    getAvailableThemes: () => availableThemes.reduce((acc, name) => {
        acc[name] = formatThemeName(name);
        return acc;
    }, {}),
    setTheme: (theme) => {
        if (!availableThemes.includes(theme)) {
            return;
        }
        persistThemePreference(theme);
        applyTheme(theme);
    },
    getFuturisticGlassEnabled: () => getStoredFuturisticGlass(),
    setFuturisticGlassEnabled: (enabled) => setFuturisticGlassEnabled(enabled)
};
