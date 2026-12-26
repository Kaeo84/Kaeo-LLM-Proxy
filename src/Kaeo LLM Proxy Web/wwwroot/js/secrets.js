// The reveal control shared by every masked input in the product: the sign-in page, the Profile
// dialog, and the admin dialogs all get the same eye inside the input's right edge. It lives here
// rather than in app.js because the sign-in page deliberately never loads app.js, and a second
// copy would drift. Loaded after jQuery, before app.js and login.js.
(function ($) {
    'use strict';

    var SVG_NS = 'http://www.w3.org/2000/svg';

    function svgEl(tag, attrs) {
        var el = document.createElementNS(SVG_NS, tag);
        for (var name in attrs) {
            if (Object.prototype.hasOwnProperty.call(attrs, name)) el.setAttribute(name, attrs[name]);
        }
        return el;
    }

    // An open or crossed-out eye, stroked with currentColor so it follows the theme. Crossed out
    // means the field is masked and clicking will reveal it.
    function eyeIcon(revealed) {
        var svg = svgEl('svg', {
            viewBox: '0 0 24 24', width: 15, height: 15, fill: 'none',
            stroke: 'currentColor', 'stroke-width': 2, 'stroke-linecap': 'round', 'stroke-linejoin': 'round',
            'aria-hidden': 'true'
        });
        if (revealed) {
            svg.appendChild(svgEl('path', { d: 'M1 12s4-7 11-7 11 7 11 7-4 7-11 7S1 12 1 12z' }));
            svg.appendChild(svgEl('circle', { cx: 12, cy: 12, r: 3 }));
        } else {
            svg.appendChild(svgEl('path', {
                d: 'M17.94 17.94A10.07 10.07 0 0 1 12 20C5 20 1 12 1 12a18.5 18.5 0 0 1 5.06-5.94' +
                  'M9.9 4.24A9.12 9.12 0 0 1 12 4c7 0 11 8 11 8a18.5 18.5 0 0 1-2.16 3.19' +
                  'm-6.72-1.07a3 3 0 1 1-4.24-4.24'
            }));
            svg.appendChild(svgEl('line', { x1: 1, y1: 1, x2: 23, y2: 23 }));
        }
        return svg;
    }

    // Wraps an existing input in .secret-wrap and pins the eye inside its right edge, so revealing
    // never widens or reflows the field. Returns the wrapper, already in place when the input was.
    // The wrapper also carries setRevealed(revealed) for callers that fill the input from the
    // server, or unmask it themselves, and need the glyph to follow the value they just put in it.
    function attachSecretToggle($input, label, startRevealed) {
        var $toggle = $('<button type="button" class="secret-toggle">');
        function setRevealed(revealed) {
            $input.attr('type', revealed ? 'text' : 'password');
            $toggle.empty()
                .append(eyeIcon(revealed))
                .attr('aria-pressed', revealed ? 'true' : 'false')
                .attr('aria-label', (revealed ? 'Hide ' : 'Show ') + label)
                .attr('title', revealed ? 'Hide' : 'Show');
        }
        setRevealed(!!startRevealed);
        $toggle.on('click', function () { setRevealed($input.attr('type') !== 'text'); });
        var $wrap = $('<div class="secret-wrap">');
        // Dialogs build their fields from the returned wrapper, while the sign-in page already has
        // its inputs in the markup. Taking over the input's position when it has one means both
        // callers get the field laid out exactly as before.
        if ($input[0].parentNode) $wrap.insertBefore($input);
        $wrap.setRevealed = setRevealed;
        return $wrap.append($input).append($toggle);
    }

    // A whole labelled password field built around attachSecretToggle, for dialogs that compose
    // their fields in jQuery rather than from markup.
    function secretField(label, hint, autocomplete) {
        var $input = $('<input type="password">').attr('autocomplete', autocomplete || 'new-password');
        var $field = $('<div class="field">')
            .append($('<label>').text(label))
            .append(attachSecretToggle($input, label));
        if (hint) $field.append($('<span class="hint">').text(hint));
        return { $field: $field, $input: $input };
    }

    window.KaeoSecrets = {
        eyeIcon: eyeIcon,
        attachSecretToggle: attachSecretToggle,
        secretField: secretField
    };
})(jQuery);
