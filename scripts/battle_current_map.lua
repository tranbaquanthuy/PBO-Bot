name = "Battle Current Map"
author = "PPORise"
description = [[Battles wild pokemon at your current map position. Catches shiny/rare pokemon. No teleportation needed.]]

local originX = nil
local originY = nil
local patrolRadius = 1
local movingRight = true

function onStart()
    originX = getPlayerX()
    originY = getPlayerY()
    movingRight = true
    log("Starting battle script at " .. getMapName() .. " (" .. originX .. "," .. originY .. ")")
end

function onPathAction()
    if isPokemonUsable(1) then
        if originX == nil or originY == nil then
            originX = getPlayerX()
            originY = getPlayerY()
        end

        local x = getPlayerX()
        local minX = originX - patrolRadius
        local maxX = originX + patrolRadius
        local targetX = x

        if movingRight then
            if x >= maxX then
                movingRight = false
                targetX = x - 1
            else
                targetX = x + 1
            end
        else
            if x <= minX then
                movingRight = true
                targetX = x + 1
            else
                targetX = x - 1
            end
        end

        return moveToCell(targetX, originY, "battle")
    else
        log("Lead pokemon not usable (fainted, 0 PP, only status moves, or moves not parsed) — heal, teach an attack, or check team packet)")
        return logout()
    end
end

function onBattleAction()
    if isOpponentShiny() or isOpponentRare() then
        return useItem("Ultra Ball") or useItem("Great Ball") or useItem("Poke Ball") or sendAnyPokemon()
    else
        return attack() or useMove("Tackle") or sendAnyPokemon() or run()
    end
end

function onLearningMove()
    return forgetAnyMoveExcept({})
end
