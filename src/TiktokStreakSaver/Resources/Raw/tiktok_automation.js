// TikTok Message Automation Script
// This script is injected into the TikTok WebView to automate messaging

(function () {
    var userName = '[UserName]';
    var message = '[Message]';
    var isGroup = '[IsGroup]' === 'true';
    var found = false;
    var chatIndex = 0;
    var chatItems = [];
    var maxScrollAttempts = 60;
    var scrollAttempts = 0;
    var checkedUsernames = {};
    var checkedConvIds = {};
    var newItemsFound = 0;
    var clickedCount = 0;
    var anyHeaderReadCount = 0;
    var headerDiagDumped = false;
    var lastSelectedHeader = '';

    var HEADER_UNREADABLE_ERROR = 'Unable to read chat header username';
    var USER_NOT_FOUND_ERROR = 'User not found in chat list';
    var PAGE_EDGE_ERROR = 'TikTok edge/server error page';
    var PAGE_BLOCKED_ERROR = 'TikTok verification or access block';

    var log = function (msg) {
        if (typeof StreakApp == 'undefined') {
            console.log(msg);
            return;
        }
        StreakApp.log(msg);
    };

    // ── Environment & Diagnostics ────────────────────────────────────────────

    var dumpEnvironment = function () {
        log('=== FULL ENVIRONMENT DUMP ===');
        log('[ENV] User Agent: ' + navigator.userAgent);
        log('[ENV] Platform: ' + navigator.platform);
        log('[ENV] Page URL: ' + window.location.href);
        log('[ENV] Page Title: ' + document.title);
        log('[ENV] Document Ready: ' + document.readyState);
        log('[ENV] Total DOM elements: ' + document.querySelectorAll('*').length);
        log('[ENV] Viewport: ' + window.innerWidth + 'x' + window.innerHeight);
        log('[ENV] Screen: ' + screen.width + 'x' + screen.height);

        log('[DOM] <html>: ' + (document.documentElement ? 'YES' : 'NO'));
        log('[DOM] <body>: ' + (document.body ? 'YES' : 'NO'));
        log('[DOM] Elements with id: ' + document.querySelectorAll('[id]').length);
        log('[DOM] Elements with class: ' + document.querySelectorAll('[class]').length);
        log('[DOM] Elements with data-e2e: ' + document.querySelectorAll('[data-e2e]').length);

        // TikTok-specific structure checks
        log('[TIKTOK] #app: ' + (document.getElementById('app') ? 'YES' : 'NO'));
        log('[TIKTOK] dm-new-conversation-list: ' + document.querySelectorAll('[data-e2e="dm-new-conversation-list"]').length);
        log('[TIKTOK] dm-new-conversation-item: ' + document.querySelectorAll('[data-e2e="dm-new-conversation-item"]').length);
        log('[TIKTOK] dm-new-chatbox: ' + document.querySelectorAll('[data-e2e="dm-new-chatbox"]').length);
        log('[TIKTOK] chat-uniqueid: ' + document.querySelectorAll('[data-e2e="chat-uniqueid"]').length);
        log('[TIKTOK] [contenteditable]: ' + document.querySelectorAll('[contenteditable]').length);

        // Framework detection
        log('[FRAMEWORK] window.React: ' + (typeof window.React !== 'undefined' ? 'YES' : 'NO'));
        log('[FRAMEWORK] __REACT_DEVTOOLS_GLOBAL_HOOK__: ' + (typeof window.__REACT_DEVTOOLS_GLOBAL_HOOK__ !== 'undefined' ? 'YES' : 'NO'));
        log('[FRAMEWORK] __NEXT_DATA__: ' + (typeof window.__NEXT_DATA__ !== 'undefined' ? 'YES' : 'NO'));

        log('=== END ENVIRONMENT DUMP ===');
    };

    var dumpDataE2eValues = function (root) {
        var scope = root || document;
        var allE2e = scope.querySelectorAll('[data-e2e]');
        var uniqueVals = {};
        for (var i = 0; i < allE2e.length; i++) {
            var val = allE2e[i].getAttribute('data-e2e');
            if (val) uniqueVals[val] = true;
        }
        var keys = Object.keys(uniqueVals);
        log('[DATA-E2E] Total elements: ' + allE2e.length + ', Unique values: ' + keys.length);

        var chunk = [];
        for (var j = 0; j < keys.length; j++) {
            chunk.push(keys[j]);
            if (chunk.length >= 15 || j === keys.length - 1) {
                log('[DATA-E2E] ' + chunk.join(', '));
                chunk = [];
            }
        }
    };

    var dumpHeaderDiagnostics = function () {
        if (headerDiagDumped) return;
        headerDiagDumped = true;
        try {
            log('=== [DIAG-HEADER] START ===');
            var chatbox = document.querySelector('[data-e2e="dm-new-chatbox"]');
            log('[DIAG-HEADER] dm-new-chatbox: ' + (chatbox ? 'YES (textLen=' + ((chatbox.textContent || '').length) + ')' : 'NO'));
            if (chatbox) {
                dumpDataE2eValues(chatbox);
            } else {
                dumpDataE2eValues(document);
            }
            var container = findChatListContainer();
            if (container) {
                var cCls = (typeof container.className === 'string' ? container.className : '').substring(0, 60);
                log('[DIAG-HEADER] listContainer: ' + container.tagName + ' e2e="' + (container.getAttribute('data-e2e') || '') + '" cls="' + cCls + '" scroll=' + container.scrollHeight + '/' + container.clientHeight);
            } else {
                log('[DIAG-HEADER] listContainer: NULL');
            }
            var allLinks = document.querySelectorAll('a[href*="/@"]');
            log('[DIAG-HEADER] Total a[href*="/@"]: ' + allLinks.length);
            var logged = 0;
            for (var i = 0; i < allLinks.length && logged < 5; i++) {
                var a = allLinks[i];
                if (isInsideChatList(a) || isInsideMessageLog(a)) continue;
                var p = a.parentElement;
                log('[DIAG-HEADER] link: ' + (a.getAttribute('href') || '') + ' parent=' + (p ? p.tagName : 'none') + ' e2e="' + (p && p.getAttribute ? (p.getAttribute('data-e2e') || '') : '') + '"');
                logged++;
            }
            log('=== [DIAG-HEADER] END ===');
        } catch (e) {
            log('[DIAG-HEADER] Error: ' + e.message);
        }
    };

    var searchUsernameInDom = function () {
        log('[USERNAME-SEARCH] Hunting for: ' + userName);
        var xpath = "//*[contains(text(), '" + userName + "')]";
        var result = document.evaluate(xpath, document, null, XPathResult.ANY_TYPE, null);
        var node = result.iterateNext();
        var foundNodes = 0;

        while (node && foundNodes < 5) {
            foundNodes++;
            var current = node;
            var path = [];
            var foundE2e = null;

            for (var k = 0; k < 8 && current && current !== document.body; k++) {
                path.unshift(current.tagName);
                if (current.hasAttribute && current.hasAttribute('data-e2e')) {
                    foundE2e = current.getAttribute('data-e2e');
                    break;
                }
                current = current.parentNode;
            }

            if (foundE2e) {
                log('[USERNAME-SEARCH] Found inside data-e2e="' + foundE2e + '" (tags: ' + path.join('>') + ')');
            } else {
                log('[USERNAME-SEARCH] Found text, no data-e2e parent. Tags: ' + path.join('>'));
            }

            node = result.iterateNext();
        }

        if (foundNodes === 0) {
            log('[USERNAME-SEARCH] CRITICAL: "' + userName + '" not found anywhere in DOM!');
        }
    };

    var detectPageError = function () {
        var bodyText = (document.body && (document.body.innerText || document.body.textContent)) || '';
        var trimmed = bodyText.trim();
        var lower = trimmed.toLowerCase();

        var isAkamaiEdgeError =
            lower.indexOf('errors.edgesuite.net') !== -1 ||
            lower.indexOf('an error occurred while processing your request') !== -1 ||
            (lower.indexOf('access denied') !== -1 && trimmed.length < 600);

        if (isAkamaiEdgeError) {
            var refMatch = trimmed.match(/Reference\s*#([a-zA-Z0-9._-]+)/i);
            var refDetail = refMatch && refMatch[1] ? (': Reference #' + refMatch[1]) : '';
            log('[PAGE-ERROR] Akamai/edge error detected' + refDetail + ' (len=' + trimmed.length + ')');
            return PAGE_EDGE_ERROR + refDetail;
        }

        if (trimmed.length > 0 && trimmed.length < 400) {
            if (lower.indexOf('captcha') !== -1 ||
                lower.indexOf('verify to continue') !== -1 ||
                lower.indexOf('drag the slider') !== -1 ||
                lower.indexOf('account suspended') !== -1) {
                log('[PAGE-ERROR] Verification/block page detected (len=' + trimmed.length + ')');
                return PAGE_BLOCKED_ERROR;
            }
        }

        return '';
    };

    var dumpFullDiagnostics = function () {
        dumpEnvironment();
        log('=== PAGE DIAGNOSTICS START ===');
        dumpDataE2eValues(document);
        searchUsernameInDom();

        var bodyText = (document.body && document.body.innerText) || '';
        log('[PAGE] Body text length: ' + bodyText.length + ' chars');
        if (bodyText.length < 200) {
            log('[PAGE] Body text (short page): ' + bodyText.substring(0, 200));
        }

        var errorIndicators = ['captcha', 'verify', 'blocked', 'suspended', 'error', 'login'];
        for (var i = 0; i < errorIndicators.length; i++) {
            if (bodyText.toLowerCase().indexOf(errorIndicators[i]) !== -1) {
                log('[PAGE] WARNING: Body contains "' + errorIndicators[i] + '"');
            }
        }

        log('=== PAGE DIAGNOSTICS END ===');
    };

    // ── Helpers for Active Panes & Conversation IDs ──────────────────────────

    var getChatbox = function () {
        return document.querySelector('[data-e2e="dm-new-chatbox"]');
    };

    var isInsideMessageLog = function (element) {
        if (!element || !element.closest) return false;
        return !!(
            element.closest('[data-e2e="dm-new-message-list"]') ||
            element.closest('[data-e2e="dm-new-chat-item"]') ||
            element.closest('[role="log"]')
        );
    };

    var getConversationId = function (item) {
        if (!item) return '';
        var cid = item.getAttribute && item.getAttribute('data-conv-id');
        if (cid) return cid;
        var wrapper = item.closest ? item.closest('[data-conversation-id]') : null;
        if (wrapper && wrapper.getAttribute) {
            return wrapper.getAttribute('data-conversation-id') || '';
        }
        return '';
    };

    // ── Chat Item Discovery ──────────────────────────────────────────────────

    var isExcludedConversationNode = function (el) {
        if (!el) return true;
        if (el.tagName === 'BUTTON') return true;
        var e2e = (el.getAttribute && el.getAttribute('data-e2e')) || '';
        if (e2e.indexOf('-list') !== -1 ||
            e2e.indexOf('-avatar') !== -1 ||
            e2e.indexOf('-nickname') !== -1 ||
            e2e.indexOf('-unread') !== -1 ||
            e2e.indexOf('more-action') !== -1) {
            return true;
        }
        return false;
    };

    var filterLeafItems = function (nodeList) {
        var raw = [];
        for (var i = 0; i < nodeList.length; i++) {
            if (!isExcludedConversationNode(nodeList[i])) {
                raw.push(nodeList[i]);
            }
        }
        var filtered = [];
        for (var j = 0; j < raw.length; j++) {
            var candidate = raw[j];
            var wrapsAnother = false;
            for (var k = 0; k < raw.length; k++) {
                if (j !== k && candidate.contains && candidate.contains(raw[k])) {
                    wrapsAnother = true;
                    break;
                }
            }
            if (!wrapsAnother) {
                filtered.push(candidate);
            }
        }
        return filtered;
    };

    var findChatItems = function () {
        // Sequential exact-first selectors: NEVER combine broad substring selectors into one querySelectorAll union.
        var orderedSelectors = [
            "[data-e2e='dm-new-conversation-item']",
            "[data-e2e='conversation-item']",
            "[data-e2e='chat-list-item']",
            "[data-e2e='chat-item']",
            "a[href*='/messages/']",
            "[class*='ConversationItem']",
            "[class*='conversation-item']"
        ];

        for (var i = 0; i < orderedSelectors.length; i++) {
            try {
                var matched = document.querySelectorAll(orderedSelectors[i]);
                if (matched.length > 0) {
                    log('[FIND] Found ' + matched.length + ' items via: ' + orderedSelectors[i]);
                    return matched;
                }
            } catch (e) { }
        }

        try {
            var broad = document.querySelectorAll("[data-e2e*='conversation']");
            var leafItems = filterLeafItems(broad);
            if (leafItems.length > 0) {
                log('[FIND] Found ' + leafItems.length + ' items via filtered fallback: conversation');
                return leafItems;
            }
        } catch (e) { }

        log('[FIND] WARNING: No chat items found with any selector');
        return [];
    };

    var findChatListContainer = function () {
        var chatbox = getChatbox();
        var activeInput = findMessageInput();
        var isSafeContainer = function (el) {
            if (!el || el === document.body || el === document.documentElement) return false;
            if (chatbox && el.contains && el.contains(chatbox)) return false;
            if (activeInput && el.contains && el.contains(activeInput)) return false;
            return true;
        };

        if (chatItems.length > 0 && chatItems[0].parentElement) {
            var parent = chatItems[0].parentElement;
            while (parent && isSafeContainer(parent)) {
                if (parent.scrollHeight > parent.clientHeight + 10) {
                    return parent;
                }
                parent = parent.parentElement;
            }
        }

        var listRoot = document.querySelector('[data-e2e="dm-new-conversation-list"]');
        if (listRoot && isSafeContainer(listRoot)) {
            if (listRoot.scrollHeight > listRoot.clientHeight + 10) {
                return listRoot;
            }
            var innerDivs = listRoot.querySelectorAll('div');
            for (var d = 0; d < innerDivs.length; d++) {
                if (isSafeContainer(innerDivs[d]) && innerDivs[d].scrollHeight > innerDivs[d].clientHeight + 10) {
                    return innerDivs[d];
                }
            }
        }

        var candidates = document.querySelectorAll('[class*="ChatList"], [class*="chatList"], [class*="conversation-list"]');
        for (var i = 0; i < candidates.length; i++) {
            if (isSafeContainer(candidates[i]) && candidates[i].scrollHeight > candidates[i].clientHeight + 10) {
                return candidates[i];
            }
        }
        return null;
    };

    // ── Scroll & Retry ───────────────────────────────────────────────────────

    var scrollAndRetry = function () {
        scrollAttempts++;
        if (scrollAttempts > maxScrollAttempts) {
            log('[SCROLL] Max scroll attempts reached (' + maxScrollAttempts + ')');
            finishNotFound();
            return;
        }
        var container = findChatListContainer();
        if (!container) {
            log('[SCROLL] No scrollable chat container found');
            finishNotFound();
            return;
        }
        var prevScrollTop = container.scrollTop;
        // Virtualized list uses ~72px rows; scroll by ~80% of one viewport to avoid skipping recycled rows.
        var stepPx = Math.max(200, Math.floor((container.clientHeight || 500) * 0.8));
        container.scrollTop += stepPx;
        log('[SCROLL] Scrolling chat list (attempt ' + scrollAttempts + '/' + maxScrollAttempts + ', step=' + stepPx + 'px)...');
        setTimeout(function () {
            chatItems = findChatItems();
            log('[SCROLL] After scroll: ' + chatItems.length + ' items, scrollTop: ' + container.scrollTop + ' (was ' + prevScrollTop + ')');

            if (container.scrollTop <= prevScrollTop) {
                log('[SCROLL] Scroll did not move — end of list');
                finishNotFound();
                return;
            }

            // Virtualized lists replace DOM nodes in-place; always scan visible items from 0 and skip checkedConvIds.
            newItemsFound = 0;
            chatIndex = 0;
            log('[SCROLL] Scanning ' + chatItems.length + ' visible items (checkedIds: ' + Object.keys(checkedConvIds).length + ', knownUsers: ' + Object.keys(checkedUsernames).length + ')');
            checkNextChat();
        }, 1200);
    };

    var finishNotFound = function () {
        if (clickedCount > 0 && anyHeaderReadCount === 0) {
            log('[RESULT] Header detection failed on all ' + clickedCount + ' clicked chats');
            dumpHeaderDiagnostics();
            reportError(HEADER_UNREADABLE_ERROR);
            return;
        }
        reportError(USER_NOT_FOUND_ERROR);
    };

    // ── Chat List Exclusion Helper ──────────────────────────────────────────

    var isInsideChatList = function (element) {
        if (!element) return false;
        var chatbox = getChatbox();
        if (chatbox && chatbox.contains && chatbox.contains(element)) return false;

        if (element.closest) {
            if (element.closest('[data-e2e="dm-new-conversation-list"]') ||
                element.closest('[data-e2e="dm-new-conversation-item"]') ||
                element.closest('[data-e2e*="conversation-item"]') ||
                element.closest('[data-e2e*="chat-list-item"]') ||
                element.closest('[class*="ConversationItem"]') ||
                element.closest('[class*="conversation-item"]') ||
                element.closest('[class*="ChatItem"]') ||
                element.closest('[class*="chat-item"]') ||
                element.closest('[data-e2e*="nav-"]') ||
                element.closest('[data-e2e="profile-icon"]') ||
                element.closest('nav') ||
                element.closest('aside')) {
                return true;
            }
        }

        var container = findChatListContainer();
        if (container && container.contains && container.contains(element)) return true;
        return false;
    };

    var isInRightPane = function (element) {
        if (!element || typeof element.getBoundingClientRect !== 'function') return true;
        if (!window.innerWidth || window.innerWidth < 900) return true;
        var listRoot = document.querySelector('[data-e2e="dm-new-conversation-list"]') || findChatListContainer();
        if (!listRoot || typeof listRoot.getBoundingClientRect !== 'function') return true;
        var listRect = listRoot.getBoundingClientRect();
        if (!listRect || listRect.width <= 0 || listRect.width >= window.innerWidth * 0.65) return true;
        var elRect = element.getBoundingClientRect();
        if (!elRect || (elRect.width === 0 && elRect.height === 0)) return true;
        return elRect.left >= listRect.right - 24;
    };

    // ── Username Detection ───────────────────────────────────────────────────

    var extractHandleFromHref = function (href) {
        if (!href) return '';
        var match = href.match(/\/@([^\/\?#]+)/);
        return (match && match[1]) ? match[1] : '';
    };

    var extractHandleFromText = function (text) {
        if (!text) return '';
        var match = text.match(/@([a-zA-Z0-9_.]+)/);
        return (match && match[1]) ? match[1] : '';
    };

    var findCurrentChatUsername = function () {
        // 1. Primary: Live TikTok dm-new-chatbox header (exclude dm-new-message-list, which holds the logged-in user's own avatar links!).
        var chatbox = getChatbox();
        if (chatbox) {
            var uniqueIdEl = chatbox.querySelector('[data-e2e="chat-uniqueid"]');
            if (uniqueIdEl && !isInsideMessageLog(uniqueIdEl)) {
                var uidHandle = extractHandleFromText(uniqueIdEl.innerText || uniqueIdEl.textContent || '');
                if (uidHandle) return uidHandle;
                var rawUid = (uniqueIdEl.innerText || uniqueIdEl.textContent || '').trim().replace(/^@/, '');
                if (/^[a-zA-Z0-9_.]+$/.test(rawUid)) return rawUid;
            }

            var boxLinks = chatbox.querySelectorAll('a[href*="/@"]');
            for (var b = 0; b < boxLinks.length; b++) {
                var bLink = boxLinks[b];
                if (isInsideMessageLog(bLink)) continue;
                var bHandle = extractHandleFromHref(bLink.getAttribute('href') || '');
                if (bHandle) return bHandle;
            }
        }

        // 2. Legacy/variant chat header selectors
        var headerSelectors = [
            '[data-e2e="chat-header"]',
            '[data-e2e="chat-room-header"]',
            '[data-e2e*="chat-header"]',
            '[class*="ChatHeader"]',
            '[class*="chatHeader"]',
            '[class*="DivChatHeader"]',
            '[class*="ChatRoomTitle"]',
            '[class*="ConversationHeader"]',
            'header'
        ];

        for (var h = 0; h < headerSelectors.length; h++) {
            var chatHeader = document.querySelector(headerSelectors[h]);
            if (!chatHeader || isInsideChatList(chatHeader) || isInsideMessageLog(chatHeader)) continue;
            var headerLink = chatHeader.querySelector('a[href*="/@"]');
            if (headerLink && !isInsideMessageLog(headerLink)) {
                var hHandle = extractHandleFromHref(headerLink.getAttribute('href') || '');
                if (hHandle) return hHandle;
            }
            var hText = chatHeader.innerText || chatHeader.textContent || '';
            var hTextHandle = extractHandleFromText(hText);
            if (hTextHandle) return hTextHandle;
        }

        // 3. Active chat room container (excluding message log and chat list)
        var chatRoom = document.querySelector('[data-e2e="chat-room"]') ||
            document.querySelector('[class*="ChatRoom"]') ||
            document.querySelector('[class*="ChatDetail"]') ||
            document.querySelector('[class*="chatDetail"]') ||
            document.querySelector('[class*="DivMessageListContainer"]');

        if (chatRoom && !isInsideChatList(chatRoom)) {
            var roomLinks = chatRoom.querySelectorAll('a[href*="/@"]');
            for (var i = 0; i < roomLinks.length; i++) {
                var rLink = roomLinks[i];
                if (isInsideChatList(rLink) || isInsideMessageLog(rLink)) continue;
                var rHandle = extractHandleFromHref(rLink.getAttribute('href') || '');
                if (rHandle) {
                    log('[HEADER] Found username in active chat room: ' + rHandle);
                    return rHandle;
                }
            }
        }

        // 4. Geometry-guarded fallback (mirrors v2.0.10 without falsely matching sidebar or message bubbles)
        var styledLinks = document.querySelectorAll('[class*="StyledLink"]');
        for (var s = 0; s < styledLinks.length; s++) {
            var sLink = styledLinks[s];
            if (isInsideChatList(sLink) || isInsideMessageLog(sLink) || !isInRightPane(sLink)) continue;
            var sHandle = extractHandleFromHref(sLink.getAttribute('href') || '');
            if (sHandle) {
                log('[HEADER] Found username via StyledLink fallback: ' + sHandle);
                return sHandle;
            }
        }

        var allLinks = document.querySelectorAll('a[href*="/@"]');
        for (var j = 0; j < allLinks.length; j++) {
            var pLink = allLinks[j];
            if (isInsideChatList(pLink) || isInsideMessageLog(pLink) || !isInRightPane(pLink)) continue;
            var pHandle = extractHandleFromHref(pLink.getAttribute('href') || '');
            if (pHandle) {
                log('[HEADER] Found username via right-pane link fallback: ' + pHandle);
                return pHandle;
            }
        }

        log('[HEADER] No chat header username detected');
        return '';
    };

    var isTargetUser = function (currentName) {
        if (!currentName || !userName) return false;
        var cleanTarget = userName.trim().replace(/^@/, '').toLowerCase();
        var cleanCurrent = currentName.trim().replace(/^@/, '').toLowerCase();
        if (isGroup) {
            return cleanCurrent.indexOf(cleanTarget) !== -1;
        }
        return cleanCurrent === cleanTarget;
    };

    // Get the header text for group matching (no profile link / uniqueid needed)
    var findCurrentChatName = function () {
        var chatbox = getChatbox();
        if (chatbox) {
            var uniqueIdEl = chatbox.querySelector('[data-e2e="chat-uniqueid"]');
            if (uniqueIdEl && !isInsideMessageLog(uniqueIdEl)) {
                var uidText = (uniqueIdEl.innerText || uniqueIdEl.textContent || '').trim();
                if (uidText) {
                    log('[HEADER] Detected as DM (has chat-uniqueid)');
                    return '';
                }
            }

            var headerLinks = chatbox.querySelectorAll('a[href*="/@"]');
            for (var b = 0; b < headerLinks.length; b++) {
                if (!isInsideMessageLog(headerLinks[b])) {
                    log('[HEADER] Detected as DM (has header profile link)');
                    return '';
                }
            }

            var nicknameEl = chatbox.querySelector('[data-e2e="dm-new-chat-nickname"]');
            if (nicknameEl && !isInsideMessageLog(nicknameEl)) {
                var nickText = (nicknameEl.innerText || nicknameEl.textContent || '').trim();
                if (nickText) {
                    log('[HEADER] Detected dm-new group chat: "' + nickText.substring(0, 40) + '"');
                    return nickText;
                }
            }
        }

        var header = document.querySelector('[data-e2e="chat-header"]') ||
            document.querySelector('[data-e2e="chat-room-header"]') ||
            document.querySelector('[class*="ChatHeader"]') ||
            document.querySelector('[class*="chatHeader"]') ||
            document.querySelector('[class*="DivChatHeader"]');
        if (!header || isInsideChatList(header) || isInsideMessageLog(header)) {
            log('[HEADER] No chat header found');
            return '';
        }

        var headerText = (header.textContent || '').trim();
        var profileLink = header.querySelector('a[href*="/@"]');
        var hasGroupClass = !!header.querySelector('[class*="group"], [class*="Group"], [class*="member"], [class*="Member"]');
        var memberMatch = headerText.match(/(\d+)\s*member/i);
        var avatars = header.querySelectorAll('img');

        log('[HEADER] Detect: profileLink=' + !!profileLink + ', groupClass=' + hasGroupClass + ', memberMatch=' + !!memberMatch + ', avatars=' + avatars.length);

        if (profileLink && !isInsideMessageLog(profileLink)) {
            log('[HEADER] Detected as DM (has profile link)');
            return '';
        }

        if (hasGroupClass || memberMatch || avatars.length > 1) {
            log('[HEADER] Detected as GROUP via markers: "' + headerText.substring(0, 30) + '"');
            return headerText;
        }

        log('[HEADER] Treating as potential group (no profile link): "' + headerText.substring(0, 30) + '"');
        return headerText;
    };

    // ── Message Input & Sending ──────────────────────────────────────────────

    var findMessageInput = function () {
        var editor = document.querySelector('[data-e2e="dm-new-input-editor"] [contenteditable="true"]') ||
            document.querySelector('[data-e2e="message-input-area"] [contenteditable="true"]') ||
            document.querySelector('[data-e2e="dm-new-chat-bottom"] [contenteditable="true"]') ||
            document.querySelector('[class*="DraftEditor-editorContainer"] [contenteditable="true"]') ||
            document.querySelector('[class*="DraftEditor-root"] [contenteditable="true"]') ||
            document.querySelector('[data-e2e="message-input"] [contenteditable="true"]') ||
            document.querySelector('div[contenteditable="true"][role="textbox"]') ||
            document.querySelector('div[contenteditable="true"]') ||
            document.querySelector('[contenteditable="true"]');

        return editor;
    };

    var stripEditorNoise = function (text) {
        return (text || '').replace(/[\u200B-\u200D\uFEFF\s]+/g, '');
    };

    var findDraftEditor = function (messageInput) {
        var key = Object.keys(messageInput).find(function (k) {
            return k.startsWith('__reactFiber$') || k.startsWith('__reactInternalInstance$');
        });

        if (!key) {
            log('[DRAFT] React fiber not found on input element');
            return null;
        }

        log('[DRAFT] Found React fiber key: ' + key.substring(0, 20) + '...');
        var fiber = messageInput[key];
        var current = fiber;
        var depth = 0;

        while (current) {
            depth++;
            if (current.stateNode && current.stateNode.editor) {
                log('[DRAFT] Found Draft.js editor at fiber depth ' + depth);
                return current.stateNode;
            }
            current = current.return;
        }

        log('[DRAFT] Draft editor instance not found (walked ' + depth + ' fiber nodes)');
        return null;
    };

    var typeWithExecCommand = function (messageInput, callback) {
        messageInput.click();
        messageInput.focus();

        setTimeout(function () {
            try {
                var selection = window.getSelection();
                var range = document.createRange();
                range.selectNodeContents(messageInput);
                range.collapse(false);
                selection.removeAllRanges();
                selection.addRange(range);
                document.execCommand('insertText', false, message);
            } catch (e) {
                log('[TYPE] execCommand error: ' + e.message);
            }

            var content = messageInput.textContent || '';
            log('[TYPE] Content after execCommand: "' + content.substring(0, 50) + '" (len=' + content.length + ')');
            setTimeout(function () {
                callback(stripEditorNoise(messageInput.textContent || '').length > 0);
            }, 300);
        }, 200);
    };

    var typeMessage = function (messageInput, callback) {
        log('[TYPE] Starting typeMessage...');

        var draftEditor = findDraftEditor(messageInput);

        if (draftEditor) {
            log('[TYPE] Using Draft.js _onPaste method');
            draftEditor.focus();

            setTimeout(function () {
                var dataTransfer = new DataTransfer();
                dataTransfer.setData('text/plain', message);

                var pasteEvent = new ClipboardEvent('paste', {
                    bubbles: true,
                    cancelable: true,
                    clipboardData: dataTransfer
                });

                try {
                    draftEditor._onPaste(pasteEvent);
                    log('[TYPE] _onPaste called successfully');
                } catch (e) {
                    log('[TYPE] _onPaste error: ' + e.message);
                }

                setTimeout(function () {
                    var content = messageInput.textContent || '';
                    log('[TYPE] Content after _onPaste: "' + content.substring(0, 50) + '" (len=' + content.length + ')');
                    if (stripEditorNoise(content).length > 0) {
                        callback(true);
                        return;
                    }
                    log('[TYPE] _onPaste left input empty — falling back to execCommand');
                    typeWithExecCommand(messageInput, callback);
                }, 300);
            }, 200);
        } else {
            log('[TYPE] Draft.js not found, falling back to execCommand');
            typeWithExecCommand(messageInput, callback);
        }
    };

    var sendMessage = function (messageInput) {
        var bottomScope = document.querySelector('[data-e2e="dm-new-chat-bottom"]') ||
            document.querySelector('[data-e2e="message-input-area"]') ||
            document;

        var sendBtn = bottomScope.querySelector('[data-e2e*="send"]') ||
            bottomScope.querySelector('[data-e2e*="Send"]') ||
            bottomScope.querySelector('button[type="submit"]');

        if (sendBtn) {
            log('[SEND] Found send button, clicking...');
            sendBtn.dispatchEvent(new Event('click', { bubbles: true }));
            return;
        }

        log('[SEND] No send button found, pressing Enter...');
        messageInput.dispatchEvent(new KeyboardEvent('keydown', {
            key: 'Enter',
            code: 'Enter',
            keyCode: 13,
            which: 13,
            bubbles: true,
            cancelable: true
        }));

        messageInput.dispatchEvent(new KeyboardEvent('keyup', {
            key: 'Enter',
            code: 'Enter',
            keyCode: 13,
            which: 13,
            bubbles: true
        }));
    };

    // ── Streak Detection ──────────────────────────────────────────────────────

    var extractThreadStreak = function () {
        try {
            var chatbox = getChatbox();
            var scope = chatbox || document;

            var streakNodes = scope.querySelectorAll(
                '[data-e2e*="streak"], [class*="streak"], [class*="Streak"], [aria-label*="streak" i], [aria-label*="Streak" i]'
            );

            for (var i = 0; i < streakNodes.length; i++) {
                var el = streakNodes[i];
                if (isInsideMessageLog(el)) continue;
                var raw = el.textContent || el.getAttribute('aria-label') || '';
                var match = raw.match(/(\d+)/);
                if (match) {
                    var val = parseInt(match[1], 10);
                    if (!isNaN(val) && val > 0 && val < 5000) {
                        log('[STREAK] Found badge streak: ' + val);
                        return val;
                    }
                }
            }

            var header = (chatbox && chatbox.firstElementChild) ||
                document.querySelector('[data-e2e="chat-room-header"], [data-e2e*="chat-header"], header, [class*="ChatHeader"], [class*="chat-header"]');
            if (header && !isInsideMessageLog(header)) {
                var headerText = header.innerText || header.textContent || '';
                var flameMatch = headerText.match(/(?:🔥|streak|streaks)\s*(\d+)/i) || headerText.match(/(\d+)\s*(?:🔥|streak|streaks)/i);
                if (flameMatch) {
                    var fVal = parseInt(flameMatch[1], 10);
                    if (!isNaN(fVal) && fVal > 0 && fVal < 5000) {
                        log('[STREAK] Found header text streak: ' + fVal);
                        return fVal;
                    }
                }

                var spans = header.querySelectorAll('span, div');
                for (var j = 0; j < spans.length; j++) {
                    var span = spans[j];
                    if (span.children.length === 0) {
                        var text = span.textContent.trim();
                        if (/^\d{1,4}$/.test(text)) {
                            var sVal = parseInt(text, 10);
                            if (sVal > 0 && sVal < 5000) {
                                log('[STREAK] Found header digit streak: ' + sVal);
                                return sVal;
                            }
                        }
                    }
                }
            }
        } catch (e) {
            log('[STREAK] Extraction error: ' + e);
        }
        return 0;
    };

    // ── Result Reporting ─────────────────────────────────────────────────────

    var reportSuccess = function () {
        var streak = extractThreadStreak();
        log('[RESULT] SUCCESS — Message sent to ' + userName + (streak > 0 ? (' (Streak: ' + streak + ')') : ''));
        if (typeof StreakApp !== 'undefined') {
            if (typeof StreakApp.onMessageSentWithStreak === 'function') {
                StreakApp.onMessageSentWithStreak(userName, true, '', streak);
            } else {
                StreakApp.onMessageSent(userName, true, '');
            }
        }
    };

    var reportError = function (errorMessage) {
        log('[RESULT] FAIL — ' + errorMessage);
        if (typeof StreakApp !== 'undefined') {
            StreakApp.onMessageSent(userName, false, errorMessage);
        }
    };

    // ── Chat Processing ──────────────────────────────────────────────────────

    var sendMessageViaButton = function (attempt) {
        attempt = attempt || 1;
        var messageInput = findMessageInput();

        if (messageInput) {
            log('[CHAT] Found message input, typing...');
            typeMessage(messageInput, function (hasContent) {
                if (!hasContent) {
                    log('[CHAT] Input remained empty after typing attempts');
                    reportError('Failed to insert message text');
                    return;
                }
                sendMessage(messageInput);
                var jitterMs = 700 + Math.floor(Math.random() * 300);
                setTimeout(reportSuccess, jitterMs);
            });
        } else if (attempt <= 4) {
            log('[CHAT] Message input not yet available, polling (attempt ' + attempt + '/4)...');
            setTimeout(function () {
                sendMessageViaButton(attempt + 1);
            }, 400);
        } else {
            log('[CHAT] Message input NOT found on page after polling');
            reportError('Message input not found');
        }
    };

    var pollOpenedHeader = function (prevName, convId, pollAttempt) {
        var delays = [400, 500, 600];
        var currentName = isGroup ? findCurrentChatName() : findCurrentChatUsername();

        if (currentName) {
            var changed = !prevName || currentName.toLowerCase().trim() !== prevName.toLowerCase().trim();
            if (changed || isTargetUser(currentName) || pollAttempt >= delays.length) {
                handleOpenedHeader(currentName, convId);
                return;
            }
        } else if (pollAttempt >= delays.length) {
            handleOpenedHeader('', convId);
            return;
        }

        setTimeout(function () {
            pollOpenedHeader(prevName, convId, pollAttempt + 1);
        }, delays[pollAttempt]);
    };

    var handleOpenedHeader = function (currentName, convId) {
        if (isGroup) {
            if (currentName) {
                log('[CHAT] Current chat: "' + currentName.substring(0, 50) + '" (group target: "' + userName + '")');
            } else {
                var dmUser = findCurrentChatUsername();
                if (dmUser) {
                    anyHeaderReadCount++;
                    lastSelectedHeader = dmUser;
                    checkedUsernames[dmUser.toLowerCase()] = true;
                    log('[CHAT] Skipping DM: @' + dmUser);
                } else {
                    dumpHeaderDiagnostics();
                }
                if (convId) checkedConvIds[convId] = true;
                chatIndex++;
                checkNextChat();
                return;
            }
        } else {
            log('[CHAT] Current chat username: "' + currentName + '" (target: "' + userName + '")');
            if (!currentName) {
                dumpHeaderDiagnostics();
            }
        }

        if (currentName) {
            anyHeaderReadCount++;
            lastSelectedHeader = currentName;
        }

        if (convId) {
            checkedConvIds[convId] = true;
        }

        var nameKey = currentName ? currentName.toLowerCase().trim() : '';

        if (nameKey && checkedUsernames[nameKey]) {
            chatIndex++;
            checkNextChat();
            return;
        }

        if (nameKey) {
            checkedUsernames[nameKey] = true;
            newItemsFound++;
        }

        if (isTargetUser(currentName)) {
            found = true;
            log('[CHAT] MATCH — Found ' + (isGroup ? 'group' : 'target user') + ': "' + currentName + '"');
            sendMessageViaButton();
            return;
        }

        chatIndex++;
        checkNextChat();
    };

    var checkNextChat = function () {
        if (found || chatIndex >= chatItems.length) {
            if (!found) {
                log('[CHAT] Exhausted ' + chatItems.length + ' visible items (' + newItemsFound + ' new), trying scroll...');
                scrollAndRetry();
            }
            return;
        }

        var chatItem = chatItems[chatIndex];
        var convId = getConversationId(chatItem);

        if (convId && checkedConvIds[convId]) {
            chatIndex++;
            setTimeout(checkNextChat, 10);
            return;
        }

        var itemLinks = chatItem.querySelectorAll('a[href*="/@"]');

        if (isGroup) {
            if (itemLinks.length > 0) {
                log('[CHAT] Item ' + (chatIndex + 1) + ' has profile link, skipping DM...');
                if (convId) checkedConvIds[convId] = true;
                chatIndex++;
                setTimeout(checkNextChat, 10);
                return;
            }
        } else {
            // Exact profile-link pre-click optimization only; never shortcut on raw preview @mention text.
            for (var i = 0; i < itemLinks.length; i++) {
                var inlineHandle = extractHandleFromHref(itemLinks[i].getAttribute('href') || '');
                if (inlineHandle) {
                    var inlineKey = inlineHandle.toLowerCase().trim();
                    if (checkedUsernames[inlineKey]) {
                        if (convId) checkedConvIds[convId] = true;
                        chatIndex++;
                        setTimeout(checkNextChat, 10);
                        return;
                    }
                    if (isTargetUser(inlineHandle)) {
                        log('[CHAT] MATCH — Found @' + inlineHandle + ' in item ' + (chatIndex + 1) + ' (pre-click link)');
                        chatItem.click();
                        found = true;
                        setTimeout(sendMessageViaButton, 800);
                        return;
                    }
                }
            }
        }

        clickedCount++;
        log('[CHAT] Clicking item ' + (chatIndex + 1) + '/' + chatItems.length + (convId ? ' (id=' + convId.split(':').pop() + ')' : ''));
        var prevName = lastSelectedHeader;
        chatItem.click();

        setTimeout(function () {
            pollOpenedHeader(prevName, convId, 0);
        }, 400);
    };

    // ── Initialization with Checkpoint Retries ───────────────────────────────

    var init = function () {
        try {
            if (userName.startsWith('@')) {
                userName = userName.substring(1);
            }

            log('[INIT] Starting automation initialization...');
            dumpEnvironment();
            log('[INIT] Target user: ' + userName);

            var earlyPageError = detectPageError();
            if (earlyPageError) {
                reportError(earlyPageError);
                return;
            }

            var activeInput = findMessageInput();
            var preCheckName = isGroup ? findCurrentChatName() : findCurrentChatUsername();
            if (preCheckName) {
                anyHeaderReadCount++;
                lastSelectedHeader = preCheckName;
            }
            if (activeInput && preCheckName && isTargetUser(preCheckName)) {
                log('[INIT] Target ' + (isGroup ? 'group' : 'chat') + ' already open with active input: ' + preCheckName);
                found = true;
                setTimeout(sendMessageViaButton, 400);
                return;
            } else if (preCheckName && isTargetUser(preCheckName)) {
                log('[INIT] Target detected in header ("' + preCheckName + '") but message input not present. Proceeding with chat list selection for reliable focus.');
            }

            chatItems = findChatItems();
            if (chatItems.length > 0) {
                log('[INIT] Found ' + chatItems.length + ' chat items immediately, starting scan');
                checkNextChat();
                return;
            }

            log('[INIT] Waiting 2s for page stabilization...');
            setTimeout(function () {
                log('[CHECKPOINT-2S] Checking for chat items (attempt 1)...');
                chatItems = findChatItems();
                log('[CHECKPOINT-2S] Found ' + chatItems.length + ' chat items');

                if (chatItems.length > 0) {
                    log('[CHECKPOINT-2S] Items found, starting chat scan');
                    checkNextChat();
                    return;
                }

                var cp2PageError = detectPageError();
                if (cp2PageError) {
                    reportError(cp2PageError);
                    return;
                }

                log('[CHECKPOINT-2S] Zero items found, running full diagnostics...');
                dumpFullDiagnostics();
                log('[CHECKPOINT-2S] Scheduling retry in 5 more seconds...');

                setTimeout(function () {
                    log('[CHECKPOINT-7S] Checking for chat items (attempt 2 after 7s total)...');
                    chatItems = findChatItems();
                    log('[CHECKPOINT-7S] Found ' + chatItems.length + ' chat items');

                    if (chatItems.length > 0) {
                        log('[CHECKPOINT-7S] Items found on retry, starting chat scan');
                        checkNextChat();
                        return;
                    }

                    var cp7PageError = detectPageError();
                    if (cp7PageError) {
                        reportError(cp7PageError);
                        return;
                    }

                    log('[CHECKPOINT-7S] Still zero items after wait, running full diagnostics again...');
                    dumpFullDiagnostics();
                    log('[CHECKPOINT-7S] Giving up - reporting error');
                    reportError('No chat items found after wait');

                }, 5000);

            }, 2000);

        } catch (e) {
            log('[INIT] EXCEPTION: ' + e.message);
            reportError('Error: ' + e.message);
        }
    };

    // Start the automation
    init();
})();
