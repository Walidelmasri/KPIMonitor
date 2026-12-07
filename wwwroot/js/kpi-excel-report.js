(() => {
    const modal = document.getElementById('kpiExcelReportModal');
    const form = document.getElementById('kpiExcelReportForm');
    if (!modal || !form) return;
    const years = document.getElementById('kpiExcelYears');
    const currentLabel = document.getElementById('kpiExcelCurrentYearLabel');
    const graphs = document.getElementById('kpiExcelGraphs');
    const error = document.getElementById('kpiExcelError');
    const generate = document.getElementById('kpiExcelGenerate');
    let loadId = 0;
    let downloading = false;
    const showError = message => {
        error.textContent = message;
        error.classList.toggle('d-none', !message);
    };
    modal.addEventListener('show.bs.modal', async () => {
        if (downloading) return;
        const id = ++loadId;
        years.textContent = 'Loading available years...';
        currentLabel.textContent = 'Current year';
        graphs.checked = false;
        generate.disabled = true;
        showError('');
        try {
            const response = await fetch(form.dataset.optionsUrl, {
                credentials: 'same-origin', cache: 'no-store', headers: { 'Accept': 'application/json', 'X-Requested-With': 'XMLHttpRequest' }
            });
            if (!response.ok || response.redirected) throw new Error('Could not load reporting years. Please sign in again if your session has expired.');
            const result = await response.json();
            if (id !== loadId) return;
            if (!Number.isInteger(result.currentYear) || !Array.isArray(result.years)) throw new Error('Unexpected reporting options.');
            currentLabel.textContent = `${result.currentYear} — Current year`;
            years.replaceChildren();
            for (const year of result.years) {
                if (!Number.isInteger(year) || year >= result.currentYear) continue;
                const row = document.createElement('div');
                row.className = 'form-check';
                const input = document.createElement('input');
                input.type = 'checkbox'; input.className = 'form-check-input';
                input.name = 'additionalYears'; input.value = String(year); input.id = `kpiExcelYear${year}`;
                const label = document.createElement('label');
                label.className = 'form-check-label'; label.htmlFor = input.id; label.textContent = String(year);
                row.append(input, label); years.append(row);
            }
            if (!years.children.length) years.textContent = 'No additional years available.';
            generate.disabled = false;
        } catch (e) {
            if (id !== loadId) return;
            years.textContent = 'Historical years unavailable.';
            showError(e.message || 'Could not load reporting options. Reopen the modal to retry.');
        }
    });
    form.addEventListener('submit', async e => {
        e.preventDefault();
        if (downloading || generate.disabled) return;
        downloading = true;
        generate.disabled = true;
        generate.textContent = 'Generating...';
        showError('');
        try {
            const url = new URL(form.action, window.location.href);
            for (const [key, value] of new FormData(form)) url.searchParams.append(key, value);
            const response = await fetch(url, { credentials: 'same-origin', cache: 'no-store' });
            const mime = 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet';
            if (!response.ok || response.redirected || !(response.headers.get('content-type') || '').includes(mime))
                throw new Error('Excel generation failed. Reopen the options and try again; sign in again if your session has expired.');
            const blob = await response.blob();
            const objectUrl = URL.createObjectURL(blob);
            const link = document.createElement('a');
            const filename = (response.headers.get('content-disposition') || '').match(/filename\s*=\s*"?([^";\r\n]+)/i);
            link.href = objectUrl;
            link.download = filename ? filename[1].trim() : 'BADEA-KPI-Report.xlsx';
            document.body.appendChild(link); link.click(); link.remove();
            setTimeout(() => URL.revokeObjectURL(objectUrl), 30000);
            bootstrap.Modal.getInstance(modal)?.hide();
        } catch (e) {
            showError(e.message || 'Could not generate the Excel report.');
        } finally {
            downloading = false;
            generate.disabled = false;
            generate.textContent = 'Generate Excel';
        }
    });
})();
