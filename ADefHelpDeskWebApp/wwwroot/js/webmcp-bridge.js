// WebMCP: offers the page tools to an AI agent built into the browser, through
// navigator.modelContext. It is registered only after the customer has allowed
// screen help, and removed when they stop it or the permission runs out. Every call goes
// through the help desk's server, which checks the permission and the site again and then
// runs the tool, so a tool the browser still holds does nothing after the permission ended.
// Browser support is experimental and
// the API has changed shape more than once, so three shapes are handled and a
// browser without it is simply left alone (no error).
(function () {
    'use strict';

    var registrations = [];
    var provided = false;
    var grant = null;   // the permission the registered tools belong to
    var timer = null;

    function answer(result) {
        return { content: [{ type: 'text', text: typeof result === 'string' ? result : JSON.stringify(result) }] };
    }

    function ended() {
        return answer({ ok: false, error: 'The permission to help on this page has ended.' });
    }

    function definitions(aiName, mine) {
        var who = aiName || 'The assistant';
        function tool(name, description, properties, required) {
            return {
                name: name,
                description: description,
                inputSchema: { type: 'object', properties: properties || {}, required: required || [] },
                execute: function (args) {
                    if (grant !== mine) {
                        return Promise.resolve(ended());
                    }
                    return mine.page.invokeMethodAsync('RunWebMcpToolAsync', name, JSON.stringify(args || {})).then(function (result) {
                        // Null: the server refused, because the permission is no longer valid
                        if (result === null || result === undefined) {
                            if (grant === mine) { window.adhdWebMcp.unregister(); }
                            return ended();
                        }
                        return answer(result);
                    }, function () {
                        // The page or its connection is gone, so nobody can check the permission
                        if (grant === mine) { window.adhdWebMcp.unregister(); }
                        return ended();
                    });
                }
            };
        }
        return [
            tool('page_outline', 'Headings and marked controls of this help desk page. Never typed values.'),
            tool('page_highlight', who + ' highlights one marked control and shows a short message.', { id: { type: 'string' }, message: { type: 'string' } }, ['id']),
            tool('page_fill', 'Types a value into one marked field. Never passwords.', { id: { type: 'string' }, value: { type: 'string' } }, ['id', 'value']),
            tool('page_click', 'Clicks one marked button. Submit, save and delete buttons are never marked.', { id: { type: 'string' } }, ['id']),
            tool('page_navigate', 'Opens another page of the help desk: home, my-tickets, profile, or ticket:<number> for one of the customer\'s tickets.', { page: { type: 'string' } }, ['page'])
        ];
    }

    window.adhdWebMcp = {
        supported: function () {
            return !!(navigator.modelContext || (window.agent && window.agent.registerTool));
        },

        // page: the .NET object that checks the permission and runs a tool.
        // milliseconds: how long the permission still lasts.
        register: function (aiName, page, milliseconds) {
            try {
                window.adhdWebMcp.unregister();
                if (!page || !(milliseconds > 0)) {
                    return false;
                }
                var mine = grant = { page: page };
                timer = setTimeout(function () {
                    if (grant === mine) { window.adhdWebMcp.unregister(); }
                }, milliseconds);
                var context = navigator.modelContext;
                var tools = definitions(aiName, mine);

                if (context && typeof context.registerTool === 'function') {
                    // Shape 1: one call per tool, which may return an object with unregister()
                    tools.forEach(function (tool) {
                        var handle = context.registerTool(tool);
                        registrations.push({ name: tool.name, handle: handle });
                    });
                } else if (context && typeof context.provideContext === 'function') {
                    // Shape 2: all tools at once
                    context.provideContext({ tools: tools });
                    provided = true;
                } else if (window.agent && typeof window.agent.registerTool === 'function') {
                    // Shape 3: an early proposal
                    tools.forEach(function (tool) {
                        window.agent.registerTool(tool);
                        registrations.push({ name: tool.name, handle: null, legacy: true });
                    });
                }
                return registrations.length > 0 || provided;
            } catch (error) {
                return false;
            }
        },

        unregister: function () {
            grant = null;
            clearTimeout(timer);
            try {
                var context = navigator.modelContext;
                registrations.forEach(function (item) {
                    if (item.handle && typeof item.handle.unregister === 'function') {
                        item.handle.unregister();
                    } else if (item.legacy && window.agent && typeof window.agent.unregisterTool === 'function') {
                        window.agent.unregisterTool(item.name);
                    } else if (context && typeof context.unregisterTool === 'function') {
                        context.unregisterTool(item.name);
                    }
                });
                if (provided && context && typeof context.provideContext === 'function') {
                    context.provideContext({ tools: [] });
                }
            } catch (error) {
                // Nothing to undo
            }
            registrations = [];
            provided = false;
            if (window.adhdPageTools) {
                window.adhdPageTools.clear();
            }
        }
    };
})();
