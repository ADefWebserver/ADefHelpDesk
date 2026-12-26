// WebMCP: offers the page tools to an AI agent built into the browser, through
// navigator.modelContext. It is registered only after the customer has allowed
// screen help, and removed when they stop it. Browser support is experimental and
// the API has changed shape more than once, so three shapes are handled and a
// browser without it is simply left alone (no error).
(function () {
    'use strict';

    var registrations = [];
    var provided = false;

    function definitions(aiName) {
        var who = aiName || 'The assistant';
        function tool(name, description, properties, required) {
            return {
                name: name,
                description: description,
                inputSchema: { type: 'object', properties: properties || {}, required: required || [] },
                execute: function (args) {
                    var result = window.adhdPageTools.run(name, args || {});
                    return { content: [{ type: 'text', text: JSON.stringify(result) }] };
                }
            };
        }
        return [
            tool('page_outline', 'Headings and marked controls of this help desk page. Never typed values.'),
            tool('page_highlight', who + ' highlights one marked control and shows a short message.', { id: { type: 'string' }, message: { type: 'string' } }, ['id']),
            tool('page_fill', 'Types a value into one marked field. Never passwords.', { id: { type: 'string' }, value: { type: 'string' } }, ['id', 'value']),
            tool('page_click', 'Clicks one marked button. Submit, save and delete buttons are never marked.', { id: { type: 'string' } }, ['id']),
            tool('page_navigate', 'Follows one marked link on this site.', { page: { type: 'string' } }, ['page'])
        ];
    }

    window.adhdWebMcp = {
        supported: function () {
            return !!(navigator.modelContext || (window.agent && window.agent.registerTool));
        },

        register: function (aiName) {
            try {
                window.adhdWebMcp.unregister();
                var context = navigator.modelContext;
                var tools = definitions(aiName);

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
