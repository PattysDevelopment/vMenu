-- vMenu wanted system bridge. Part of vMenu, not a separate resource: the C# server owns every
-- wanted rule, and this file only does the two things C# cannot do cleanly, which is to hear
-- ND_Core's character events and to talk to MariaDB through oxmysql. Both are optional. Without
-- ND_Core heat is kept per session; without oxmysql it is kept in memory until vMenu restarts.

local LOADED = 'vMenu.Enhanced:Wanted:CharacterLoaded'
local UNLOADED = 'vMenu.Enhanced:Wanted:CharacterUnloaded'
local SAVE = 'vMenu.Enhanced:Wanted:Save'

local tableReady = false

local function enabled()
    local value = GetConvar('vMenu.Enhanced.Wanted.Enabled', 'false'):lower():gsub('"', '')
    return value == 'true' or value == '1' or value == 'yes' or value == 'on'
end

local function hasDatabase()
    return GetResourceState('oxmysql') == 'started'
end

local function ensureTable()
    if tableReady or not hasDatabase() then return tableReady end

    exports.oxmysql:query_async([[
        CREATE TABLE IF NOT EXISTS `vmenu_wanted` (
            `charid` INT NOT NULL,
            `heat_score` FLOAT NOT NULL DEFAULT 0,
            `stars` TINYINT NOT NULL DEFAULT 0,
            `last_x` FLOAT NULL,
            `last_y` FLOAT NULL,
            `last_z` FLOAT NULL,
            `updated_at` TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
            PRIMARY KEY (`charid`)
        )
    ]])

    tableReady = true
    return true
end

local function characterLoaded(src, charid)
    src, charid = tonumber(src), tonumber(charid)
    if not src or not charid or not enabled() then return end

    CreateThread(function()
        local heat, x, y, z, saved = 0.0, 0.0, 0.0, 0.0, false

        if ensureTable() then
            local row = exports.oxmysql:single_async(
                'SELECT heat_score, last_x, last_y, last_z FROM vmenu_wanted WHERE charid = ?', { charid })

            if row then
                saved = true
                heat = tonumber(row.heat_score) or 0.0
                x, y, z = tonumber(row.last_x) or 0.0, tonumber(row.last_y) or 0.0, tonumber(row.last_z) or 0.0
            end
        end

        TriggerEvent(LOADED, src, charid, saved, heat + 0.0, x + 0.0, y + 0.0, z + 0.0)
    end)
end

AddEventHandler('ND:characterLoaded', function(character)
    if type(character) == 'table' then
        characterLoaded(character.source, character.id)
    end
end)

AddEventHandler('ND:characterUnloaded', function(src, character)
    if type(character) == 'table' and tonumber(character.id) then
        TriggerEvent(UNLOADED, tonumber(src) or 0, tonumber(character.id))
    end
end)

-- Only the C# server raises this. Clients cannot raise a local server event.
AddEventHandler(SAVE, function(charid, heat, stars, x, y, z)
    if GetInvokingResource() ~= nil and GetInvokingResource() ~= GetCurrentResourceName() then return end
    charid = tonumber(charid)
    if not charid or not ensureTable() then return end

    exports.oxmysql:update([[
        INSERT INTO vmenu_wanted (charid, heat_score, stars, last_x, last_y, last_z)
        VALUES (?, ?, ?, ?, ?, ?)
        ON DUPLICATE KEY UPDATE heat_score = VALUES(heat_score), stars = VALUES(stars),
            last_x = VALUES(last_x), last_y = VALUES(last_y), last_z = VALUES(last_z)
    ]], { charid, tonumber(heat) or 0, tonumber(stars) or 0, tonumber(x), tonumber(y), tonumber(z) })
end)

-- After a vMenu restart, pick up every character that is already loaded.
CreateThread(function()
    Wait(2000)
    if GetResourceState('ND_Core') ~= 'started' then return end

    local ok, players = pcall(function() return exports.ND_Core:getPlayers() end)
    if not ok or type(players) ~= 'table' then return end

    for _, character in pairs(players) do
        if type(character) == 'table' then
            characterLoaded(character.source, character.id)
        end
    end
end)
