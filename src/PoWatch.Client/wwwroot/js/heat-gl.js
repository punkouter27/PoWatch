// Lightweight Canvas2D motion heatmap for replay grids (replaces 14 KB WebGL2 fluid shader).
(function () {
    'use strict';

    function draw(canvas, values, cols = 16, rows = 9) {
        if (!canvas || !values) return;
        const ctx = canvas.getContext('2d');
        if (!ctx) return;
        const w = canvas.width = canvas.clientWidth || 320;
        const h = canvas.height = canvas.clientHeight || 180;
        ctx.clearRect(0, 0, w, h);
        const cw = w / cols;
        const ch = h / rows;
        for (let r = 0; r < rows; r++) {
            for (let c = 0; c < cols; c++) {
                const v = Math.max(0, Math.min(1, Number(values[r * cols + c]) || 0));
                if (v < 0.02) continue;
                const red = Math.round(60 + v * 195);
                const green = Math.round(140 + (1 - Math.abs(v - 0.5) * 2) * 80);
                const blue = Math.round(255 * (1 - v * 0.85));
                ctx.fillStyle = `rgba(${red}, ${green}, ${blue}, ${(0.12 + v * 0.65).toFixed(3)})`;
                ctx.fillRect(c * cw, r * ch, Math.ceil(cw), Math.ceil(ch));
            }
        }
    }

    function release(canvas) {
        if (!canvas) return;
        const ctx = canvas.getContext('2d');
        ctx?.clearRect(0, 0, canvas.width, canvas.height);
    }

    window.powatchHeat = { draw, release };
})();
