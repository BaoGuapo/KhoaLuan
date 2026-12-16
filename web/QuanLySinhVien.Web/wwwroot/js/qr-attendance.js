(() => {
    'use strict';
    const root = document.getElementById('qr-attendance');
    if (!root) return;
    const $ = id => document.getElementById(id);
    const student = root.dataset.student === 'true';
    let stream, scanning = false, challenge, mode, frames = [], sessionId, qrExpires, sessionExpires, busy = false;
    let poll, scanFrame, farSeen = new Set(), farPrimed = false;
    // Mỗi mã QR sống đúng 15 giây theo đồng hồ máy chủ. qrExpires/sessionExpires đã quy đổi sang đồng hồ
    // của trình duyệt (trừ độ lệch giờ), nên bộ đếm và thời điểm đổi mã khớp với hạn thật của mã.
    const QR_LIFETIME_MS = 15000;
    let lastQr = null, presentCount = 0, qrLifetime = QR_LIFETIME_MS, presenting = false, wakeLock = null;
    let liveRunning = false, captureRun = 0, guidanceTimer, poseGate;

    const message = (text, error = false) => { $('attendance-status').textContent = text; $('attendance-status').style.color = error ? '#b42318' : '#087443'; };

    // Điểm danh bắt buộc có vị trí: lấy ngay sau khi quét được QR, trước bước khuôn mặt. Không lấy được
    // (tắt định vị, từ chối quyền, sai số quá lớn) thì báo lỗi và sinh viên quay lại bước quét QR.
    const SAI_SO_TOI_DA_MET = 200;
    let viTriDiemDanh = null;
    function layViTri() {
        if (!navigator.geolocation || !window.isSecureContext)
            return Promise.reject(new Error('Trình duyệt không hỗ trợ định vị. Hãy mở trang bằng HTTPS trên điện thoại có GPS.'));
        return new Promise((resolve, reject) => {
            navigator.geolocation.getCurrentPosition(
                p => p.coords.accuracy > SAI_SO_TOI_DA_MET
                    ? reject(new Error(`Vị trí chưa đủ chính xác (sai số khoảng ${Math.round(p.coords.accuracy)} m). Bật định vị chính xác, ra chỗ thoáng rồi quét lại mã QR.`))
                    : resolve({ viDo: p.coords.latitude, kinhDo: p.coords.longitude, doChinhXacMet: p.coords.accuracy }),
                e => reject(new Error(e.code === 1
                    ? 'Bạn chưa cho phép truy cập vị trí. Hãy bật định vị và cấp quyền vị trí cho trang này rồi quét lại mã QR.'
                    : 'Không lấy được vị trí. Hãy bật định vị (GPS) rồi quét lại mã QR.')),
                { enableHighAccuracy: true, timeout: 10000, maximumAge: 30000 });
        });
    }
    // API trả thời gian UTC có khi thiếu hậu tố Z; thêm vào để trình duyệt đổi đúng sang giờ Việt Nam.
    const gioUtc = value => new Date(/[zZ]|[+-]\d\d:?\d\d$/.test(value) ? value : `${value}Z`);
    const TRANG_THAI = { CoMat: 'Có mặt', DiTre: 'Đi trễ', Vang: 'Vắng', CoPhep: 'Vắng có phép', ChuaDiemDanh: 'Chưa điểm danh' };
    const tenTrangThai = value => TRANG_THAI[value] || value || '—';
    const ghiChuViTri = result => result.ketQuaViTri === 'NgoaiKhuonVien'
        ? ` Lưu ý: vị trí của bạn cách cơ sở khoảng ${result.khoangCachMet} m, giảng viên sẽ thấy ghi chú này.`
        : '';
    async function api(operation, body, params = {}) {
        const query = new URLSearchParams(params);
        const controller = new AbortController();
        const deadline = operation === 'guidance' ? setTimeout(() => controller.abort(), 10000) : null;
        let response;
        try { response = await fetch(`${root.dataset.apiRoot || '/diem-danh/api/'}${operation}?${query}`, {
            method: body === undefined ? 'GET' : 'POST', cache: 'no-store',
            signal: controller.signal,
            headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': root.querySelector('[name="__RequestVerificationToken"]').value },
            body: body === undefined ? undefined : JSON.stringify(body)
        }); } finally { clearTimeout(deadline); }
        const text = await response.text();
        let value; try { value = text ? JSON.parse(text) : {}; } catch { value = {}; }
        if (!response.ok) throw new Error(value.message || (response.status === 401 ? 'Phiên đăng nhập hết hạn. Hãy đăng nhập lại.' : `Yêu cầu thất bại (${response.status}).`));
        return value;
    }
    function stopLive() { liveRunning = false; captureRun++; clearTimeout(guidanceTimer); poseGate?.pause(); }
    function stopCamera() { stopLive(); scanning = false; cancelAnimationFrame(scanFrame); stream?.getTracks().forEach(x => x.stop()); stream = null; $('attendance-video').srcObject = null; }
    function cancelCapture() { stopCamera(); challenge = null; frames = []; $('captured-photos').replaceChildren(); $('pose-feedback').textContent = ''; $('pose-oval').hidden = true; $('capture-section').hidden = true; }
    async function camera(front) {
        stopCamera();
        if (!window.isSecureContext || !navigator.mediaDevices?.getUserMedia) throw new Error('Camera cần HTTPS hoặc localhost.');
        stream = await navigator.mediaDevices.getUserMedia({ video: { facingMode: { ideal: front ? 'user' : 'environment' }, width: { ideal: 960 }, height: { ideal: 720 } }, audio: false });
        $('capture-section').hidden = false;
        // Chỉ lật hình như gương với camera trước; camera sau quét QR phải hiện đúng chiều.
        const facing = stream.getVideoTracks()[0]?.getSettings().facingMode;
        const video = $('attendance-video'); video.classList.toggle('no-mirror', facing ? facing !== 'user' : !front);
        video.srcObject = stream; await video.play();
    }
    function instruction() {
        $('capture-instruction').textContent = frames.length === 3 ? 'Đã nhận đủ ba động tác. Kiểm tra ảnh trước khi gửi xác minh.' : [`Bước 1/3: Nhìn thẳng vào camera.`, `Bước 2/3: Quay nhẹ đầu sang ${challenge.direction === 'left' ? 'trái' : 'phải'} của bạn, giữ mặt trong khung.`, 'Bước 3/3: Nhìn thẳng trở lại.'][frames.length];
        $('capture-frame').textContent = frames.length === 3 ? 'Gửi xác minh' : liveRunning ? 'Tạm dừng' : 'Bắt đầu xác thực trực tiếp';
    }
    async function beginCapture(value, type) {
        challenge = value; mode = type; frames = [];
        await camera(true);
        poseGate = new FacePoseGuide.Gate(value.direction);
        $('captured-photos').replaceChildren(); $('pose-feedback').textContent = 'Chỉ nhận ảnh khi đúng động tác và giữ ổn định.'; $('pose-oval').hidden = false;
        $('capture-title').textContent = type === 'enroll' ? 'Đăng ký khuôn mặt' : '2. Xác minh khuôn mặt';
        $('verified-account').textContent = `${value.maSinhVien} · ${value.hoTen}${value.tenMonHoc ? ` · ${value.tenMonHoc} · ${value.maLopHocPhan}` : ''}`;
        $('capture-frame').hidden = false; $('capture-frame').disabled = false; instruction();
        $('capture-section').scrollIntoView({ behavior: 'smooth', block: 'start' });
    }
    function cameraFrame() {
        const video = $('attendance-video');
        if (!video.videoWidth || video.readyState < 2) throw new Error('Camera chưa sẵn sàng.');
        const scale = Math.min(1, 960 / Math.max(video.videoWidth, video.videoHeight));
        const canvas = document.createElement('canvas'); canvas.width = Math.round(video.videoWidth * scale); canvas.height = Math.round(video.videoHeight * scale);
        canvas.getContext('2d').drawImage(video, 0, 0, canvas.width, canvas.height);
        return canvas.toDataURL('image/jpeg', 0.85).split(',')[1];
    }
    async function observe(run) {
        if (!liveRunning || run !== captureRun || !challenge || !stream) return;
        const id = challenge.challengeId;
        try {
            if (Date.now() >= Date.parse(challenge.expiresAtUtc)) throw new Error('Lượt xác minh hết hạn. Hãy bắt đầu lại.');
            const frame = cameraFrame();
            const observation = await api('guidance', { challengeId: id, frame });
            if (run !== captureRun || !liveRunning || id !== challenge?.challengeId) return;
            const result = poseGate.sample(observation, frame);
            $('pose-feedback').textContent = result.message;
            $('pose-feedback').style.color = result.stable || result.accepted ? '#087443' : '#975a16';
            $('pose-oval').style.borderColor = result.stable || result.accepted ? '#26a977' : '#d9a441';
            if (result.accepted) {
                frames = [...poseGate.frames];
                const image = document.createElement('img'); image.src = `data:image/jpeg;base64,${frame}`; image.alt = `Ảnh đã xác thực bước ${frames.length}`; image.style.cssText = 'width:90px;height:100px;object-fit:cover;border:2px solid #26a977;border-radius:12px';
                $('captured-photos').append(image);
                if (result.complete) stopLive();
                instruction();
            }
        } catch (e) {
            if (run !== captureRun) return;
            stopLive(); instruction(); $('pose-feedback').textContent = e.message;
        } finally {
            if (run === captureRun && liveRunning) guidanceTimer = setTimeout(() => observe(run), 650);
        }
    }
    async function capture() {
        if (busy || !challenge || !stream) return;
        if (frames.length < 3) {
            if (liveRunning) { stopLive(); instruction(); $('pose-feedback').textContent = 'Đã tạm dừng.'; return; }
            liveRunning = true; const run = ++captureRun; instruction(); await observe(run); return;
        }
        busy = true; $('capture-frame').disabled = true;
        try {
            if (Date.now() >= Date.parse(challenge.expiresAtUtc)) throw new Error('Lượt xác minh hết hạn. Hãy bắt đầu lại.');
            stopCamera(); message('Đang xác minh người thật và khuôn mặt…');
            const viTri = mode === 'confirm' ? viTriDiemDanh : null;
            const result = await api(mode, { challengeId: challenge.challengeId, frames, consent: true, ...(viTri ? { viTri } : {}), ...(mode === 'enroll' ? { storeReviewPhotosConsent: true } : {}) });
            cancelCapture();
            message((result.message || `Đã ghi nhận có mặt lúc ${gioUtc(result.thoiGianCheckInUtc).toLocaleTimeString('vi-VN')}.`) + ghiChuViTri(result));
            if (mode === 'enroll') await loadProfile();
            if (mode === 'confirm') await loadHistory();
        } catch (e) { cancelCapture(); message(`${e.message} Hãy bắt đầu lại để lấy lượt xác minh mới.`, true); }
        finally { busy = false; $('capture-frame').disabled = false; }
    }
    async function scanQr() {
        if (busy) return;
        try {
            await camera(false); scanning = true; $('capture-frame').hidden = true;
            $('pose-oval').hidden = true; $('pose-feedback').textContent = ''; $('captured-photos').replaceChildren();
            $('capture-title').textContent = 'Quét QR trên màn hình giảng viên'; $('verified-account').textContent = '';
            $('capture-instruction').textContent = 'Đưa toàn bộ QR vào khung hình.';
            const canvas = document.createElement('canvas'); const context = canvas.getContext('2d', { willReadFrequently: true });
            let last = 0;
            const decode = async now => {
                if (!scanning) return;
                const video = $('attendance-video');
                if (video.videoWidth && now - last > 200) {
                    last = now; const scale = Math.min(1, 800 / video.videoWidth);
                    canvas.width = Math.round(video.videoWidth * scale); canvas.height = Math.round(video.videoHeight * scale);
                    context.drawImage(video, 0, 0, canvas.width, canvas.height);
                    const data = context.getImageData(0, 0, canvas.width, canvas.height);
                    const code = jsQR(data.data, data.width, data.height);
                    if (code) {
                        stopCamera(); busy = true; message('Đang lấy vị trí của bạn…');
                        try {
                            viTriDiemDanh = null;
                            viTriDiemDanh = await layViTri();
                            message('Đang kiểm tra tài khoản và lớp học…');
                            const value = await api('scan', { qrToken: code.data }); await beginCapture(value, 'confirm'); message('Tài khoản thuộc lớp. Hãy thực hiện ba bước xác minh.');
                        }
                        catch (e) { cancelCapture(); message(e.message, true); } finally { busy = false; }
                        return;
                    }
                }
                scanFrame = requestAnimationFrame(decode);
            };
            scanFrame = requestAnimationFrame(decode);
        } catch (e) { cancelCapture(); message(e.message, true); }
    }
    async function loadProfile() {
        const profile = await api('profile');
        $('profile-status').textContent = profile.daDuyet ? 'Hồ sơ đã được duyệt, dùng cho tất cả lớp. Không cần đăng ký hoặc duyệt lại theo môn.' : profile.daDangKy ? 'Đã đăng ký, đang chờ CBQL hoặc Admin xác minh và duyệt một lần. Không cần đăng ký lại.' : 'Bạn chưa đăng ký khuôn mặt. Đăng ký một lần để dùng cho tất cả lớp.';
        $('start-enrollment').disabled = profile.daDangKy;
        $('face-consent').disabled = profile.daDangKy;
    }
    async function loadHistory() {
        const rows = await api('my-results'); $('my-results').replaceChildren();
        for (const row of rows) {
            const p = document.createElement('p'); p.textContent = `${new Date(row.ngayHoc).toLocaleDateString('vi-VN')} · ${row.maLopHocPhan} · ${row.tenMonHoc} · ${tenTrangThai(row.trangThai)}${row.thoiGianCheckInUtc ? ` · ${gioUtc(row.thoiGianCheckInUtc).toLocaleTimeString('vi-VN')}` : ''}`;
            $('my-results').append(p);
        }
        if (!rows.length) $('my-results').textContent = 'Chưa có kết quả điểm danh.';
    }
    async function loadLessons() {
        const rows = await api('lessons'); $('lesson').replaceChildren();
        for (const row of rows) {
            const option = new Option(`${new Date(row.ngayHoc).toLocaleDateString('vi-VN')} · ${row.maLopHocPhan} · ${row.tenMonHoc}${row.daChot ? ' · Đã chốt' : ''}`, row.maBuoiHoc);
            option.dataset.sessionId = row.sessionId || ''; option.disabled = row.daChot;
            if (row.maBuoiHoc === root.dataset.lesson) option.selected = true;
            $('lesson').append(option);
        }
        if (!rows.length) message('Hôm nay không có buổi học nào để mở điểm danh QR.');
    }
    async function updateSession() {
        if (!sessionId) return;
        const value = await api('qr', undefined, { id: sessionId });
        const skew = Date.parse(value.serverNowUtc) - Date.now();
        qrExpires = Date.parse(value.qrExpiresAtUtc) - skew; sessionExpires = Date.parse(value.sessionExpiresAtUtc) - skew;
        qrLifetime = Math.max(1, Date.parse(value.qrExpiresAtUtc) - Date.parse(value.serverNowUtc));
        $('qr-area').hidden = false; $('qr-image').replaceChildren();
        new QRCode($('qr-image'), { text: value.qrToken, width: 300, height: 300, correctLevel: QRCode.CorrectLevel.M });
        $('session-title').textContent = `${value.maLopHocPhan} · ${value.tenMonHoc} · ${value.maBuoiHoc}`;
        $('close-session').disabled = false;
        lastQr = value;
        if (presenting) renderPresentQr();
        loadResults().catch(() => { });
    }
    async function loadResults() {
        const rows = await api('results', undefined, { id: sessionId }); $('attendance-results').replaceChildren();
        const present = rows.filter(row => row.trangThai === 'CoMat' || row.trangThai === 'DiTre');
        const far = present.filter(row => row.ketQuaViTri === 'NgoaiKhuonVien');
        for (const row of rows) {
            const tr = document.createElement('tr');
            for (const value of [row.maSinhVien, row.hoTen, tenTrangThai(row.trangThai), row.thoiGianCheckIn ? gioUtc(row.thoiGianCheckIn).toLocaleTimeString('vi-VN') : '—']) {
                const td = document.createElement('td'); td.textContent = value; tr.append(td);
            }
            tr.append(viTriCell(row));
            if (far.includes(row)) tr.classList.add('row-warning');
            $('attendance-results').append(tr);
        }
        $('attendance-summary').textContent = `${present.length} có mặt · ${far.length} ngoài khuôn viên`;
        presentCount = present.length; $('present-count').textContent = presentCount;
        // Báo một lần cho mỗi sinh viên mới bị GPS ghi nhận ở xa; lần tải đầu chỉ ghi nhớ, không báo dồn.
        const fresh = far.filter(row => !farSeen.has(row.maSinhVien));
        fresh.forEach(row => farSeen.add(row.maSinhVien));
        if (farPrimed) for (const row of fresh)
            window.showToast?.('Ngoài khuôn viên', `${row.maSinhVien} · ${row.hoTen} điểm danh cách cơ sở khoảng ${Math.round(row.khoangCachMet)} m. Hãy kiểm tra lại.`, 'warning');
        farPrimed = true;
    }
    function viTriCell(row) {
        const td = document.createElement('td');
        if (row.trangThai !== 'CoMat' && row.trangThai !== 'DiTre') { td.textContent = '—'; return td; }
        const badge = document.createElement('span');
        if (row.ketQuaViTri === 'NgoaiKhuonVien') { badge.className = 'badge badge-warning'; badge.textContent = `Cách ${Math.round(row.khoangCachMet)} m`; }
        else if (row.ketQuaViTri === 'TrongKhuonVien') { badge.className = 'badge badge-success'; badge.textContent = 'Trong khuôn viên'; }
        else { td.textContent = '—'; return td; }
        td.append(badge); return td;
    }
    // Đổi mã đúng lúc mã hiện tại hết hạn (không dùng setInterval cố định vì thời gian tải làm lệch nhịp).
    function scheduleRefresh() {
        clearTimeout(poll);
        if (!sessionId || Date.now() >= sessionExpires) { showPresentEnded(); return; }
        poll = setTimeout(() => Date.now() >= sessionExpires - 100
            ? (($('qr-area').hidden = true), showPresentEnded(), message('Phiên điểm danh đã hết thời gian.'))
            : updateSession().then(scheduleRefresh).catch(e => {
            clearTimeout(poll); $('qr-area').hidden = true; message(e.message, true); showPresentEnded();
        }), Math.max(0, qrExpires - Date.now()));
    }
    async function resume(id) {
        clearTimeout(poll); sessionId = id; farSeen = new Set(); farPrimed = false;
        await updateSession();
        scheduleRefresh();
    }
    // Kích thước mã theo khung nhìn thật; trang có zoom toàn cục (site.css) nên chia lại cho hệ số zoom.
    function renderPresentQr() {
        if (!lastQr) return;
        const zoom = parseFloat(getComputedStyle(document.documentElement).zoom) || 1;
        const side = Math.floor(Math.min(innerHeight / zoom - 260, (innerWidth / zoom) * 0.55));
        $('present-qr').replaceChildren();
        new QRCode($('present-qr'), { text: lastQr.qrToken, width: Math.max(side, 240), height: Math.max(side, 240), correctLevel: QRCode.CorrectLevel.M });
        $('present-title').textContent = `${lastQr.tenMonHoc}`;
        $('present-subtitle').textContent = `Lớp ${lastQr.maLopHocPhan} · ${new Date().toLocaleDateString('vi-VN')}`;
        $('present-ended').hidden = true; $('qr-present').classList.remove('is-ended');
    }
    function tickPresent() {
        if (!presenting || !sessionId) return;
        const leftMs = Math.max(0, qrExpires - Date.now());
        $('present-qr-timer').textContent = `${Math.ceil(leftMs / 1000)} giây`;
        $('present-qr-bar').style.width = `${Math.min(100, (leftMs / qrLifetime) * 100)}%`;
        const sessionLeft = Math.max(0, sessionExpires - Date.now());
        $('present-session-timer').textContent = `${Math.floor(sessionLeft / 60000)}:${String(Math.floor(sessionLeft / 1000) % 60).padStart(2, '0')}`;
        if (sessionLeft === 0) showPresentEnded();
    }
    function showPresentEnded() {
        if (!presenting) return;
        $('present-qr').replaceChildren(); $('present-ended').hidden = false; $('qr-present').classList.add('is-ended');
    }
    async function openPresent() {
        if (!sessionId || !lastQr) throw new Error('Mở hoặc xem phiên đang mở trước khi trình chiếu.');
        presenting = true; $('qr-present').hidden = false; document.body.classList.add('is-presenting');
        $('present-url').textContent = `${location.host}/diem-danh`;
        $('present-count').textContent = presentCount;
        renderPresentQr(); tickPresent();
        // Toàn màn hình và giữ màn hình sáng là tiện ích: trình duyệt từ chối thì vẫn trình chiếu trong trang.
        try { await document.documentElement.requestFullscreen?.(); } catch { }
        try { wakeLock = await navigator.wakeLock?.request('screen'); } catch { wakeLock = null; }
    }
    function closePresent() {
        if (!presenting) return;
        presenting = false; $('qr-present').hidden = true; document.body.classList.remove('is-presenting');
        if (document.fullscreenElement) document.exitFullscreen?.().catch(() => { });
        wakeLock?.release?.().catch(() => { }); wakeLock = null;
    }
    async function guarded(action) { if (busy) return; busy = true; try { await action(); } catch (e) { message(e.message, true); } finally { busy = false; } }
    $('capture-frame').onclick = capture; $('cancel-capture').onclick = cancelCapture;
    if (student) {
        if (root.dataset.enrollment === 'true') {
            loadProfile().catch(e => message(e.message, true));
            $('start-enrollment').onclick = () => guarded(async () => {
                if (!$('face-consent').checked) throw new Error('Cần đồng ý xử lý dữ liệu khuôn mặt.');
                await beginCapture(await api('enrollment-challenge', {}), 'enroll');
            });
        } else {
            $('scan-qr').onclick = scanQr;
            $('refresh-history').onclick = () => guarded(loadHistory);
            loadHistory().catch(e => message(e.message, true));
        }
    } else {
        loadLessons().catch(e => message(e.message, true));
        $('open-session').onclick = () => guarded(async () => {
            const minutes = Number($('duration').value); if (!Number.isInteger(minutes) || minutes < 1 || minutes > 30) throw new Error('Thời gian từ 1 đến 30 phút.');
            const value = await api('open', { minutes }, { code: $('lesson').value }); await resume(value.sessionId); await loadLessons(); message('Đã mở phiên điểm danh.');
        });
        $('resume-session').onclick = () => guarded(async () => { const id = $('lesson').selectedOptions[0]?.dataset.sessionId; if (!id) throw new Error('Buổi học chưa có phiên đang mở.'); await resume(id); });
        $('close-session').onclick = () => guarded(async () => { await api('close', {}, { id: sessionId }); clearTimeout(poll); closePresent(); sessionId = null; lastQr = null; $('qr-area').hidden = true; $('close-session').disabled = true; await loadLessons(); message('Đã đóng phiên.'); });
        setInterval(() => { if (sessionId && qrExpires) $('qr-countdown').textContent = `QR còn ${Math.max(0, Math.ceil((qrExpires - Date.now()) / 1000))} giây · Phiên còn ${Math.floor(Math.max(0, sessionExpires - Date.now()) / 60000)}:${String(Math.floor(Math.max(0, sessionExpires - Date.now()) / 1000) % 60).padStart(2, '0')}`; tickPresent(); }, 250);
        $('present-open').onclick = () => guarded(openPresent);
        $('present-close').onclick = closePresent;
        document.addEventListener('keydown', event => { if (presenting && event.key === 'Escape') closePresent(); });
        // Thoát toàn màn hình bằng phím của trình duyệt cũng đóng màn hình trình chiếu.
        document.addEventListener('fullscreenchange', () => { if (presenting && !document.fullscreenElement) closePresent(); });
        window.addEventListener('resize', () => { if (presenting) renderPresentQr(); });
        // Trình duyệt tự nhả khóa màn hình khi chuyển tab; quay lại thì xin lại.
        document.addEventListener('visibilitychange', async () => { if (presenting && !document.hidden) { try { wakeLock = await navigator.wakeLock?.request('screen'); } catch { } } });
    }
    window.addEventListener('pagehide', () => { stopCamera(); clearTimeout(poll); frames = []; });
    document.addEventListener('visibilitychange', () => { if (document.hidden) cancelCapture(); });
})();



