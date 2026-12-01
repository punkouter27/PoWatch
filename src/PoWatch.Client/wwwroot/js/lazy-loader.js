// lazy-loader.js
// Loads optional, route-specific JS bridges on first interop call so cold page loads don't fetch
// replay, 3D pose, cloth simulation, TTS, or local-AI scripts until a user actually opens them.
(() => {
    const loaded = new Map();

    function loadOne(src) {
        if (loaded.has(src)) return loaded.get(src);
        const promise = new Promise((resolve, reject) => {
            const script = document.createElement('script');
            script.src = src;
            script.async = false;
            script.onload = () => resolve(true);
            script.onerror = () => {
                loaded.delete(src);
                reject(new Error(`Failed to load ${src}`));
            };
            document.head.appendChild(script);
        });
        loaded.set(src, promise);
        return promise;
    }

    async function ensure(scripts) {
        for (const src of scripts) await loadOne(src);
        return true;
    }

    window.powatchLoader = { ensure };
})();
