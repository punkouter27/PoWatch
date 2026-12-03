// Particle & volumetric smoke advection overlay (fx.js): renders deterministic luminous embers,
// curl-advected soft volumetric smoke puffs, and subtle refractive arrival rings over .live-feed
// or a replay canvas. Strictly bounded particle/puff budgets and zero DOM layout reads during ticks.
(() => {
    'use strict';
    const visual = window.powatchVisual;
    const colors = ['#8fdcff', '#5b9cff', '#f5a524'];
    const MAX_PARTICLES = 140;
    const MAX_PUFFS = 28;
    const MAX_RINGS = 6;
    let canvas, ctx, frame = 0, previous = 0, particles = [], puffs = [], rings = [], serial = 0;
    let cachedSource = null, cachedRect = null, rectObserver = null;

    function clear() {
        cancelAnimationFrame(frame);
        frame = 0;
        particles = [];
        puffs = [];
        rings = [];
        ctx?.clearRect(0, 0, innerWidth, innerHeight);
    }

    function invalidateRect() {
        cachedRect = null;
    }

    function sourceRect(source) {
        if (!source) return { left: 0, top: innerHeight * 0.1, width: innerWidth, height: innerHeight * 0.5 };
        if (source === cachedSource && cachedRect) return cachedRect;
        if (typeof ResizeObserver === 'function') {
            if (cachedSource !== source) {
                rectObserver?.disconnect();
                cachedSource = source;
                rectObserver = new ResizeObserver(invalidateRect);
                rectObserver.observe(source);
            }
        }
        cachedRect = source.getBoundingClientRect();
        return cachedRect;
    }

    function burst(pan = 0, seed, anchor, accentColor) {
        if (visual.reduced.matches || document.hidden) return;
        const source = anchor ?? document.querySelector('.live-feed');
        if (source && !visual.visible(source)) return;
        ensureCanvas();
        const rect = sourceRect(source);
        const x = rect.left + rect.width * (0.5 + Math.max(-1, Math.min(1, Number(pan) || 0)) * 0.4);
        const y = rect.top + rect.height * 0.45;
        const rand = visual.random(seed ?? `burst-${serial++}`);
        const count = Math.floor(28 * visual.quality);
        particles = particles.slice(-(MAX_PARTICLES - count));
        for (let i = 0; i < count; i++) {
            const angle = rand() * Math.PI * 2, speed = 45 + rand() * 110;
            particles.push({
                x, y,
                vx: Math.cos(angle) * speed,
                vy: Math.sin(angle) * speed - 35,
                life: 0.7 + rand() * 0.4,
                maxLife: 1.1,
                color: accentColor || colors[i % colors.length],
            });
        }
        // Soft volumetric smoke wisps & optical refraction ring (only when rich Canvas2D is available).
        if (ctx && typeof ctx.createRadialGradient === 'function' && visual.quality >= 0.5) {
            const puffCount = Math.max(2, Math.floor(6 * visual.quality));
            puffs = puffs.slice(-(MAX_PUFFS - puffCount));
            for (let i = 0; i < puffCount; i++) {
                const a = rand() * Math.PI * 2;
                const spd = 12 + rand() * 26;
                puffs.push({
                    x: x + (rand() - 0.5) * 14,
                    y: y + (rand() - 0.5) * 14,
                    vx: Math.cos(a) * spd,
                    vy: Math.sin(a) * spd - 16,
                    radius: 12 + rand() * 14,
                    life: 0.75 + rand() * 0.45,
                    maxLife: 1.2,
                    phase: rand() * Math.PI * 2,
                    color: accentColor || colors[i % colors.length],
                });
            }
            rings = rings.slice(-(MAX_RINGS - 1));
            rings.push({
                x, y,
                radius: 6,
                maxRadius: Math.min(84, Math.max(42, rect.width * 0.14)),
                life: 0.48,
                maxLife: 0.48,
                color: accentColor || colors[0],
            });
        }
        if (!frame) { previous = 0; frame = requestAnimationFrame(tick); }
    }

    function ensureCanvas() {
        if (!canvas) {
            canvas = document.createElement('canvas');
            canvas.className = 'fx-burst';
            canvas.setAttribute('aria-hidden', 'true');
            document.body.append(canvas);
            ctx = canvas.getContext('2d');
        }
        const dpr = Math.min(devicePixelRatio || 1, 2) * visual.quality;
        if (canvas.width !== Math.round(innerWidth * dpr) || canvas.height !== Math.round(innerHeight * dpr)) {
            canvas.width = Math.round(innerWidth * dpr);
            canvas.height = Math.round(innerHeight * dpr);
        }
        ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    }

    /** GPU-friendly glowing particle + volumetric wisp trail emitted along a tracked centroid over .live-feed. */
    function trail(xNorm, yNorm, color) {
        if (visual.reduced.matches || document.hidden) return;
        const source = document.querySelector('.live-feed');
        if (!source || !visual.visible(source)) return;
        ensureCanvas();
        const rect = sourceRect(source);
        const x = rect.left + rect.width * Math.max(0, Math.min(1, Number(xNorm) || 0.5));
        const y = rect.top + rect.height * Math.max(0, Math.min(1, Number(yNorm) || 0.5));
        particles = particles.slice(-(MAX_PARTICLES - 4));
        for (let i = 0; i < 4; i++) {
            particles.push({
                x: x + (Math.random() - 0.5) * 10,
                y: y + (Math.random() - 0.5) * 10,
                vx: (Math.random() - 0.5) * 24,
                vy: -12 - Math.random() * 18,
                life: 0.55 + Math.random() * 0.35,
                maxLife: 0.9,
                color: color || colors[i % colors.length],
            });
        }
        if (ctx && typeof ctx.createRadialGradient === 'function' && visual.quality >= 0.55) {
            puffs = puffs.slice(-(MAX_PUFFS - 1));
            puffs.push({
                x, y,
                vx: (Math.random() - 0.5) * 12,
                vy: -14 - Math.random() * 10,
                radius: 10 + Math.random() * 8,
                life: 0.65,
                maxLife: 0.65,
                phase: Math.random() * Math.PI * 2,
                color: color || colors[0],
            });
        }
        if (!frame) { previous = 0; frame = requestAnimationFrame(tick); }
    }

    function tick(now) {
        frame = 0;
        if (document.hidden || visual.reduced.matches) { clear(); return; }
        const elapsed = previous ? now - previous : 16.7;
        visual.budget(now, elapsed);
        const dt = Math.min(elapsed / 1000, 0.04);
        previous = now;
        ctx.clearRect(0, 0, innerWidth, innerHeight);

        // Layer 1: Volumetric smoke puffs advected by lightweight analytic curl drift.
        if (puffs.length && typeof ctx.createRadialGradient === 'function') {
            puffs = puffs.filter(s => (s.life -= dt) > 0);
            for (const s of puffs) {
                const age = 1 - s.life / s.maxLife;
                const curlX = Math.sin(s.y * 0.025 + now * 0.002 + s.phase) * 18;
                const curlY = Math.cos(s.x * 0.025 - now * 0.0018 + s.phase) * 12 - 10;
                s.vx += (curlX - s.vx) * Math.min(1, dt * 2.2);
                s.vy += (curlY - s.vy) * Math.min(1, dt * 2.2);
                s.x += s.vx * dt;
                s.y += s.vy * dt;
                const r = s.radius * (1 + age * 1.45);
                const alpha = Math.sin(Math.min(1, age) * Math.PI) * 0.16;
                const grad = ctx.createRadialGradient(s.x, s.y, r * 0.08, s.x, s.y, r);
                grad.addColorStop(0, s.color);
                grad.addColorStop(1, 'transparent');
                ctx.globalAlpha = alpha;
                ctx.fillStyle = grad;
                ctx.beginPath();
                ctx.rect(s.x - r, s.y - r, r * 2, r * 2);
                ctx.fill();
            }
        }

        // Layer 2: Refractive arrival shimmer rings.
        if (rings.length && typeof ctx.stroke === 'function') {
            rings = rings.filter(r => (r.life -= dt) > 0);
            for (const r of rings) {
                const t = 1 - r.life / r.maxLife;
                const eased = 1 - Math.pow(1 - t, 3);
                const rad = r.radius + (r.maxRadius - r.radius) * eased;
                ctx.globalAlpha = (1 - t) * 0.34;
                ctx.strokeStyle = r.color;
                ctx.lineWidth = Math.max(0.75, 2.2 * (1 - t));
                ctx.beginPath();
                ctx.ellipse(r.x, r.y, rad, rad * 0.88, 0, 0, Math.PI * 2);
                ctx.stroke();
            }
        }

        // Layer 3: Crisp luminous embers (bounded <= 140, deterministic arc geometry).
        particles = particles.filter(p => (p.life -= dt) > 0);
        for (const p of particles) {
            p.vx *= Math.exp(-1.6 * dt);
            p.vy += (95 - p.vy * 0.8) * dt;
            p.x += p.vx * dt; p.y += p.vy * dt;
            if (p.x < 2 || p.x > innerWidth - 2) { p.vx *= -0.5; p.x = Math.max(2, Math.min(innerWidth - 2, p.x)); }
            if (p.y > innerHeight - 3) { p.y = innerHeight - 3; p.vy = -Math.abs(p.vy) * 0.45; }
            ctx.globalAlpha = Math.min(1, p.life * 2);
            ctx.fillStyle = p.color;
            ctx.beginPath(); ctx.arc(p.x, p.y, 1 + p.life * 1.5, 0, Math.PI * 2); ctx.fill();
        }
        ctx.globalAlpha = 1;
        if (particles.length || puffs.length || rings.length) frame = requestAnimationFrame(tick);
    }

    document.addEventListener('visibilitychange', () => { if (document.hidden) clear(); });
    if (typeof window.addEventListener === 'function') {
        window.addEventListener('resize', invalidateRect, { passive: true });
        window.addEventListener('scroll', invalidateRect, { passive: true });
    }
    visual.reduced.addEventListener('change', clear);
    window.powatchFx = { burst, trail, clear };
})();
