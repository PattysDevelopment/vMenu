-- vMenu wanted system bridge. Part of vMenu, not a separate resource: the C# server owns every
-- wanted rule, and this file only does the two things C# cannot do cleanly, which is to hear
-- ND_Core's character events and to talk to MariaDB through oxmysql. Both are optional. Without
-- ND_Core heat is kept per session; without oxmysql it is kept in memory until vMenu restarts.
-- Heat is saved to the character_heat table, which the department web panel reads for its map.

local LOADED = 'vMenu.Enhanced:Wanted:CharacterLoaded'
local UNLOADED = 'vMenu.Enhanced:Wanted:CharacterUnloaded'
local SAVE = 'vMenu.Enhanced:Wanted:Save'

local tableReady = false
local warnedNoDatabase = false
local loggedFirstSave = false

local function enabled()
    local value = GetConvar('vMenu.Enhanced.Wanted.Enabled', 'false'):lower():gsub('"', '')
    return value == 'true' or value == '1' or value == 'yes' or value == 'on'
end

local function hasDatabase()
    return GetResourceState('oxmysql') == 'started'
end

-- One row per ND_Core character. The department web panel (mamba-web) reads this table for its dispatch
-- map, so keep it in step with sql/character_heat.sql.
local CREATE_TABLE = [[
    CREATE TABLE IF NOT EXISTS `character_heat` (
        `char_id` INT NOT NULL,
        `character_name` VARCHAR(101) NULL DEFAULT NULL,
        `heat_score` FLOAT NOT NULL DEFAULT 0,
        `stars` TINYINT UNSIGNED NOT NULL DEFAULT 0,
        `last_coords` VARCHAR(128) NULL DEFAULT NULL,
        `reason` VARCHAR(255) NULL DEFAULT NULL,
        `is_online` TINYINT(1) NOT NULL DEFAULT 0,
        `updated_at` TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
        PRIMARY KEY (`char_id`),
        KEY `idx_character_heat_stars` (`stars`, `updated_at`)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4
]]

-- Heat saved by earlier versions of this bridge, copied across once. Rows already in character_heat win.
local COPY_OLD_TABLE = [[
    INSERT IGNORE INTO `character_heat` (`char_id`, `heat_score`, `stars`, `last_coords`, `is_online`)
    SELECT `charid`, `heat_score`, `stars`,
        IF(`last_x` IS NULL OR (`last_x` = 0 AND `last_y` = 0), NULL,
            CONCAT('{"x":', ROUND(`last_x`, 1), ',"y":', ROUND(`last_y`, 1), ',"z":', ROUND(COALESCE(`last_z`, 0), 1), '}')),
        0
    FROM `vmenu_wanted`
]]

local function ensureTable()
    if tableReady or not hasDatabase() then return tableReady end

    exports.oxmysql:query_async(CREATE_TABLE)

    local old = exports.oxmysql:scalar_async([[
        SELECT COUNT(*) FROM information_schema.TABLES
        WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'vmenu_wanted'
    ]])
    if tonumber(old) and tonumber(old) > 0 then
        exports.oxmysql:query_async(COPY_OLD_TABLE)
    end

    -- Nobody is in the server while it starts, so nobody is online. Characters already loaded
    -- (a vMenu restart) are marked online again by their next save.
    exports.oxmysql:query_async('UPDATE `character_heat` SET `is_online` = 0 WHERE `is_online` = 1')

    local database = exports.oxmysql:scalar_async('SELECT DATABASE()')
    print(('[vMenu wanted] Saving wanted heat to %s.character_heat. The department panel must read the same database.')
        :format(tostring(database)))

    tableReady = true
    return true
end

-- RP names, so the panel can show them without joining nd_characters. Filled as characters load.
local names = {}

local function nameOf(character)
    local first, last = character.firstname, character.lastname
    if type(first) ~= 'string' and type(last) ~= 'string' then
        return type(character.fullname) == 'string' and character.fullname or nil
    end
    local name = (('%s %s'):format(first or '', last or '')):gsub('^%s+', ''):gsub('%s+$', '')
    return name ~= '' and name:sub(1, 101) or nil
end

local function round1(value)
    value = tonumber(value)
    if not value or value ~= value or value == math.huge or value == -math.huge then return nil end
    return math.floor(value * 10 + 0.5) / 10
end

local function coordsJson(x, y, z)
    x, y, z = round1(x), round1(y), round1(z) or 0.0
    if not x or not y or (x == 0 and y == 0) then return nil end
    return json.encode({ x = x, y = y, z = z })
end

local function characterLoaded(src, charid, name)
    src, charid = tonumber(src), tonumber(charid)
    -- Not gated on enabled(): the C# side needs to know the charid even while the system is off, or turning
    -- it on later would leave everyone keyed by connection and nothing would reach character_heat.
    if not src or not charid then return end

    if name then names[charid] = name end

    CreateThread(function()
        local heat, x, y, z, reason, saved = 0.0, 0.0, 0.0, 0.0, '', false

        if ensureTable() then
            local row = exports.oxmysql:single_async(
                'SELECT heat_score, last_coords, reason FROM character_heat WHERE char_id = ?', { charid })

            if row then
                saved = true
                heat = tonumber(row.heat_score) or 0.0
                reason = type(row.reason) == 'string' and row.reason or ''

                local ok, coords = pcall(json.decode, row.last_coords or '')
                if ok and type(coords) == 'table' then
                    x, y, z = tonumber(coords.x) or 0.0, tonumber(coords.y) or 0.0, tonumber(coords.z) or 0.0
                end
            end
        end

        TriggerEvent(LOADED, src, charid, saved, heat + 0.0, x + 0.0, y + 0.0, z + 0.0, reason)
    end)
end

AddEventHandler('ND:characterLoaded', function(character)
    if type(character) == 'table' then
        characterLoaded(character.source, character.id, nameOf(character))
    end
end)

AddEventHandler('ND:characterUnloaded', function(src, character)
    if type(character) == 'table' and tonumber(character.id) then
        TriggerEvent(UNLOADED, tonumber(src) or 0, tonumber(character.id))
    end
end)

-- Only the C# server raises this. Clients cannot raise a local server event.
AddEventHandler(SAVE, function(charid, heat, stars, x, y, z, reason, online)
    if GetInvokingResource() ~= nil and GetInvokingResource() ~= GetCurrentResourceName() then return end
    charid = tonumber(charid)
    if not charid then return end
    if not ensureTable() then
        if not warnedNoDatabase then
            warnedNoDatabase = true
            print('^3[vMenu wanted] oxmysql is not started, so wanted heat is not saved and the department panel sees nothing.^7')
        end
        return
    end

    stars = math.max(0, math.min(5, math.floor(tonumber(stars) or 0)))
    reason = type(reason) == 'string' and reason ~= '' and reason:sub(1, 255) or nil

    -- A save without a position keeps the last one the table has.
    exports.oxmysql:update([[
        INSERT INTO character_heat (char_id, character_name, heat_score, stars, last_coords, reason, is_online)
        VALUES (?, ?, ?, ?, ?, ?, ?)
        ON DUPLICATE KEY UPDATE
            character_name = COALESCE(VALUES(character_name), character_name),
            heat_score = VALUES(heat_score),
            stars = VALUES(stars),
            last_coords = COALESCE(VALUES(last_coords), last_coords),
            reason = VALUES(reason),
            is_online = VALUES(is_online)
    ]], {
        charid,
        names[charid],
        tonumber(heat) or 0,
        stars,
        coordsJson(x, y, z),
        reason,
        (online == true or online == 1) and 1 or 0,
    }, function(affected)
        if not loggedFirstSave and stars > 0 then
            loggedFirstSave = true
            print(('[vMenu wanted] Saved character %d at %d star(s) to character_heat (%s).')
                :format(charid, stars, tostring(affected)))
        end
    end)
end)

-- After a vMenu restart, pick up every character that is already loaded.
CreateThread(function()
    Wait(2000)
    print(('[vMenu wanted] vMenu.Enhanced.Wanted.Enabled is %s, oxmysql is %s, ND_Core is %s.')
        :format(enabled() and 'on' or 'OFF', GetResourceState('oxmysql'), GetResourceState('ND_Core')))
    if not enabled() then
        print('^3[vMenu wanted] The wanted system is off: GTA NPC police stay on and nothing is saved for the panel. '
            .. 'Add  setr vMenu.Enhanced.Wanted.Enabled true  to server.cfg.^7')
    end
    if GetResourceState('ND_Core') ~= 'started' then return end

    local ok, players = pcall(function() return exports.ND_Core:getPlayers() end)
    if not ok or type(players) ~= 'table' then return end

    for _, character in pairs(players) do
        if type(character) == 'table' then
            characterLoaded(character.source, character.id, nameOf(character))
        end
    end
end)
