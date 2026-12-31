using System.Text.RegularExpressions;

namespace AscNet.Common.Database.Transfer
{
    /// <summary>One change-history note or error detail, as a kind and its values, so the page can say it in the player's language.</summary>
    public sealed record ToolTextInfo(string Kind, IReadOnlyDictionary<string, string> Args);

    /// <summary>
    /// The database tool writes its history notes and refusal details in English for the log. This reads them back as a kind
    /// plus values (the uid, a character id, a count …) for the page to put in Japanese or English. Notes it does not know
    /// stay as they are; the page then shows the English text.
    /// </summary>
    public static class ToolText
    {
        // History notes start with "player {uid}: " (player page) or "UID {uid}: " (stages).
        static readonly Regex Prefix = new(@"^(?:player|UID) (?<uid>\d+): ", RegexOptions.CultureInvariant);

        static readonly (string Kind, Regex Pattern)[] Notes = Build(
            // The specific notes first: generic ones below (e.g. "remove <kind> <id>") would also match some of these.
            ("relink.talent", @"Relink character (?<character>\d+) style (?<style>\d+) talent (?<talent>\d+) level (?<level>\d+)"),
            ("relink.formMax", @"Relink character (?<character>\d+) style (?<style>\d+) talents maxed"),
            ("relink.formReset", @"Relink character (?<character>\d+) style (?<style>\d+) talents reset"),
            ("relink.style", @"Relink character (?<character>\d+) style (?<style>\d+)"),
            ("relink.wear", @"Relink character (?<character>\d+) slot (?<slot>\d+) equip #(?<equip>\d+)"),
            ("relink.unwear", @"Relink character (?<character>\d+) slot (?<slot>\d+) emptied"),
            ("relink.level", @"Relink character (?<character>\d+) level (?<level>\d+)"),
            ("relink.maxLevel", @"Relink character (?<character>\d+) max level"),
            ("relink.charTalents", @"Relink character (?<character>\d+) talents maxed"),
            ("relink.maxLevels", @"Relink all characters max level"),
            ("relink.allTalents", @"Relink all talents maxed"),
            ("relink.fight", @"Relink fight character (?<character>\d+)"),
            ("relink.item", @"Relink item (?<relinkItem>\d+) count (?<count>\d+)"),
            ("relink.fill", @"Relink items filled"),
            ("relink.equipAdd", @"Relink equip (?<relinkEquip>\d+) added ×(?<count>\d+)"),
            ("relink.equipLevel", @"Relink equip #(?<equip>\d+) trait level (?<level>\d+)"),
            ("relink.equipMaxAll", @"Relink all equips maxed"),
            ("relink.equipMax", @"Relink equips maxed \((?<count>\d+)\)"),
            ("relink.equipLock", @"Relink equips (?<state>locked|unlocked) \((?<count>\d+)\)"),
            ("relink.equipDiscard", @"Relink equips (?<state>marked for disposal|unmarked) \((?<count>\d+)\)"),
            ("relink.equipRemove", @"Relink equips removed \((?<count>\d+)\)"),
            ("relink.stage", @"Relink stage (?<relinkStage>\d+) cleared"),
            ("relink.stageOff", @"Relink stage (?<relinkStage>\d+) record removed"),
            ("relink.stageAll", @"Relink all stages cleared"),
            ("relink.rank", @"Relink rank (?<rank>auto|\d+) score (?<score>auto|\d+)"),
            ("relink.weekly", @"Relink weekly drop boosts reset"),
            ("relink.tutorial", @"Relink tutorial (?<state>finished|not finished)"),
            ("relink.max", @"Relink everything maxed"),
            ("mode.reset", @"mode (?<mode>\w+) reset"),
            ("mode.entryRemove", @"mode (?<mode>\w+) (?<field>\w+) (?<id>[\w-]+) removed"),
            ("mode.entry", @"mode (?<mode>\w+) (?<field>\w+) (?<id>[\w-]+)"),
            ("mode.set", @"mode (?<mode>\w+) (?<field>\w+)"),
            ("mission.period", @"mission period reset"),
            ("mission.claim", @"claim mission (?<task>\d+)"),
            ("mission.claimAll", @"claim all (?<missionKind>\w+) missions"),
            ("mission.achieve", @"achieve mission (?<task>\d+)"),
            ("mission.marked", @"mission (?<task>\d+) marked claimed"),
            ("mission.again", @"mission (?<task>\d+) claimable again"),
            ("active.set", @"(?<period>daily|weekly) activeness (?<value>\d+)"),
            ("active.claim", @"claim (?<period>daily|weekly) activeness rewards"),
            ("active.again", @"(?<period>daily|weekly) activeness rewards claimable again"),
            ("dorm.open", @"open dorm room (?<room>\d+)"),
            ("dorm.rename", @"rename dorm room (?<room>\d+)"),
            ("dorm.place", @"dorm character (?<character>\d+) to room (?<room>\d+)"),
            ("dorm.moodAll", @"dorm all characters mood/vitality"),
            ("dorm.mood", @"dorm character (?<character>\d+) mood/vitality"),
            ("team.set", @"team (?<team>\d+)"),
            ("team.delete", @"delete saved team (?<team>\d+)"),
            ("friend.remove", @"remove friend (?<player>\d+)"),
            ("friend.remark", @"remark for friend (?<player>\d+)"),
            ("friend.unblock", @"unblock (?<player>\d+)"),
            ("friend.answer", @"(?<answer>accept|refuse) friend request from (?<player>\d+)"),
            ("friend.request", @"friend request to (?<player>\d+)"),
            ("draw.clear", @"clear research history (?<group>\d+)"),
            ("draw.today", @"research (?<draw>\d+) today count reset"),
            ("guild.wait", @"guild join wait cleared"),
            ("bp.clearAll", @"Border Pact all chapters cleared"),
            ("bp.stage", @"Border Pact chapter (?<chapter>\d+) stage (?<stage>\d+) reset"),
            ("bp.clear", @"Border Pact chapter (?<chapter>\d+) cleared"),
            ("bp.reset", @"Border Pact chapter (?<chapter>\d+) reset"),
            ("bp.garrisonOff", @"Border Pact chapter (?<chapter>\d+) garrison removed"),
            ("bp.garrison", @"Border Pact chapter (?<chapter>\d+) garrison (?<character>\d+)"),
            ("norman.set", @"Norman (?<field>endurance|power) (?<value>\d+)"),
            ("norman.stage", @"Norman group (?<group>\d+) stage (?<stage>\d+) reset"),
            ("norman.group", @"Norman group (?<group>\d+) reset"),
            ("clash.end", @"Clash Reflection run ended"),
            ("clash.best", @"Clash Reflection best time (?<group>\d+) removed"),
            ("oc.rollback", @"Overclock Simulation chapter (?<chapter>\d+) rollback"),
            ("oc.record", @"Overclock Simulation chapter (?<chapter>\d+) record reset"),
            ("inshot.teach", @"Boss Inshot tutorial (?<state>passed|not passed)"),
            ("wz.tier", @"War Zone tier (?<tier>\d+)"),
            ("wz.zone", @"War Zone zone (?<area>auto|\d+)"),
            ("wz.fluctuation", @"War Zone fluctuation (?<level>\d+)"),
            ("wz.reset", @"War Zone reset"),
            ("ppc.tier", @"Pain Cage tier (?<tier>\d+)"),
            ("ppc.attempts", @"Pain Cage attempts used (?<count>\d+)"),
            ("ppc.codex", @"Pain Cage codex scores reset"),
            ("ppc.boss", @"Intensive Battle boss (?<section>\d+)"),
            ("ppc.weakness", @"Intensive Battle weakness (?<group>\d+)"),
            ("ppc.default", @"Intensive Battle back to the weekly default"),
            ("forge.clear", @"Arena Forge personal bests cleared"),
            ("forge.remove", @"Arena Forge personal best removed"),
            ("recommend.all", @"recommended gear for all characters"),
            ("bulk", @"bulk (?<action>[a-z]+\.[a-z]+)"),
            ("recommend.one", @"recommended gear for character (?<character>\d+)"),
            ("chars.maxAll", @"max all characters"),
            ("chars.max", @"max character (?<character>\d+)"),
            ("chars.addAll", @"add all characters"),
            ("equips.addAll", @"add all equipment"),
            ("equips.maxAll", @"max all equipment"),
            ("equips.max", @"max equipment (?<equip>\d+)"),
            ("equips.maxSome", @"max (?<count>\d+) equipment"),
            ("equips.removeSome", @"removed (?<count>\d+) equipment"),
            ("equips.dismantle", @"dismantled (?<count>\d+) equipment"),
            ("equips.lock", @"locked (?<count>\d+) equipment"),
            ("equips.unlock", @"unlocked (?<count>\d+) equipment"),
            ("equip.awake", @"#(?<equip>\d+) hypertune slot (?<slot>\d+) (?<state>on|off)"),
            ("items.addAll", @"add all items"),
            ("coating.unlock", @"coating (?<item>\d+) unlocked"),
            ("fashion.unlock", @"fashion (?<fashion>\d+) unlocked"),
            ("char.add", @"character (?<character>\d+) added"),
            ("char.set", @"character (?<character>\d+)"),
            ("equip.add", @"equipment (?<equipTemplate>\d+) added"),
            ("equip.set", @"equipment (?<equip>\d+)"),
            ("equip.remove", @"equipment (?<equip>\d+) removed"),
            ("item.remove", @"item (?<item>\d+) removed"),
            ("item.set", @"item (?<item>\d+) → (?<count>\d+)"),
            ("item.add", @"added item (?<item>\d+) ×(?<count>\d+)"),
            ("items.add", @"added (?<count>\d+) items"),
            ("player.importNew", @"imported as a new player from UID (?<source>\d+)"),
            ("player.importReplace", @"replaced by UID (?<source>\d+) from a file"),
            ("skill.level", @"character (?<character>\d+) skill (?<skill>\d+) level (?<level>\d+)"),
            ("skill.switch", @"character (?<character>\d+) uses skill (?<skill>\d+)"),
            ("skill.unlock", @"character (?<character>\d+) skills unlocked"),
            ("skill.max", @"character (?<character>\d+) skills maxed"),
            ("awaken.level", @"character (?<character>\d+) awaken group (?<group>\d+) level (?<level>\d+)"),
            ("awaken.switch", @"character (?<character>\d+) uses awaken skill (?<skill>\d+)"),
            ("awaken.max", @"character (?<character>\d+) awaken maxed"),
            ("char.weaponFashion", @"character (?<character>\d+) weapon coating (?<weaponFashion>\d+)"),
            ("char.wear", @"character (?<character>\d+) wears #(?<equip>\d+)"),
            ("char.outfit", @"character (?<character>\d+) wears outfit (?<fashion>\d+)"),
            ("equip.off", @"#(?<equip>\d+) taken off"),
            ("equip.progress", @"#(?<equip>\d+) breakthrough (?<breakthrough>[-\d]+) level (?<level>[-\d]+)"),
            ("equip.resonance", @"#(?<equip>\d+) resonance (?<slot>\d+) (?<kind>\w+) (?<id>\d+)"),
            ("equip.overrun", @"#(?<equip>\d+) overrun (?<level>\d+)"),
            ("equip.suit", @"#(?<equip>\d+) overrun suit (?<suit>\d+)"),
            ("equip.suitRemove", @"#(?<equip>\d+) overrun suit (?<suit>\d+) removed"),
            ("cub.add", @"CUB (?<partnerTemplate>\d+) added"),
            ("cub.set", @"CUB #(?<partner>\d+) changed"),
            ("cub.skill", @"CUB #(?<partner>\d+) skill (?<skill>\d+) level (?<level>\d+)"),
            ("cub.max", @"CUB #(?<partner>\d+) maxed"),
            ("cub.carry", @"CUB #(?<partner>\d+) with character (?<character>\d+)"),
            ("cub.main", @"CUB #(?<partner>\d+) main skill (?<skill>\d+)"),
            ("cub.passive", @"CUB #(?<partner>\d+) support skills (?<skills>[\d,]*)"),
            ("cub.lock", @"CUB #(?<partner>\d+) (?<state>locked|unlocked)"),
            ("mail.send", @"mail ""(?<title>.*)"" sent"),
            ("mail.delete", @"mail ""(?<title>.*)"" deleted"),
            ("unlock", @"unlock (?<kind>[a-z ]+?) (?<target>all|\d+)(?: ×(?<count>\d+))?"),
            ("cosmetic.remove", @"remove (?<kind>[a-z ]+?) (?<id>\d+)"),
            ("look", @"look \((?<parts>.*)\)"),
            ("pity", @"research pity (?<group>\d+)"),
            ("signin.again", @"sign-in (?<sign>\d+) can be claimed again today"),
            ("pass.level", @"battle pass level (?<level>\d+)"),
            ("pass.open", @"battle pass tier (?<tier>\d+) opened"),
            ("pass.again", @"battle pass tier (?<tier>\d+) rewards claimable again"),
            ("stage.set", @"(?<stage>.*) \((?<stageId>\d+)\): cleared, (?<stars>\d) stars"),
            ("stage.remove", @"(?<stage>.*) \((?<stageId>\d+)\): record removed"),
            ("stage.chapter", @"chapter (?<chapterKind>\w+) (?<chapter>\d+) \(difficulty (?<difficulty>\d+)\): all stages cleared"),
            ("stage.all", @"all ordinary stages cleared \(stage all\)"),
            ("profile", @"(?<parts>(?:name|sign|level \d+|honor level \d+)(?:, (?:name|sign|level \d+|honor level \d+))*)"));

        // Notes that do not start with a player prefix.
        static readonly (string Kind, Regex Pattern)[] Plain = Build(
            ("account.delete", @"UID (?<uid>\d+) \((?<name>.*)\) deleted; backup (?<backup>.+)"),
            ("tree", @"(?<collection>[a-z_]+): (?<ops>(?:set|unset|insert|remove|move|replace) .*)"));

        // Refusal details shown after a translated error prefix.
        static readonly (string Kind, Regex Pattern)[] Errors = Build(
            ("err.gameRefused", @"The game refused (?<what>.+?) \(code (?<code>-?\d+)\)\.?"),
            ("err.noCharacter", @"(?:The player|Player \d+) (?:has no|does not have) character (?<character>\d+)\.?"),
            ("err.noRecommendation", @"Recommendation (?<target>\d+) is not one of character (?<character>\d+)'s\.?"),
            ("err.noEquip", @"(?:The player|Player \d+) has no equipment #?(?<equip>\d+)\.?"),
            ("err.noItem", @"Player \d+ has no item (?<item>\d+)\.?"),
            ("err.noCub", @"The player has no CUB #(?<partner>\d+)\.?"),
            ("err.skillLevel", @"Skill (?<skill>\d+) level must be 1-(?<cap>-?\d+) \(effective limit (?<ceiling>\d+) minus resonance, overrun and Border Pact levels\)\.?"),
            ("err.skillCap", @"Rejected: character (?<character>\d+) skill (?<skill>\d+) is level (?<level>\d+); with this change the client allows at most level (?<cap>\d+).*"),
            ("err.equipLevel", @"Rejected: #(?<equip>\d+) .* level must be 1\.\.(?<max>\d+) at breakthrough (?<breakthrough>\d+).*"),
            ("err.equipBreakthrough", @"Rejected: #(?<equip>\d+) .* breakthrough must be 0\.\.(?<max>\d+)\.?"),
            ("err.overrunRange", @"Rejected: overrun level must be 0\.\.(?<max>\d+) for this weapon.*"),
            ("err.overrunFirst", @"Rejected: raise the overrun level first\.?"),
            ("err.notWeapon", @"Rejected: #(?<equip>\d+) is not a weapon\.?"),
            ("err.notInPool", @"Rejected: .* is not in this (?:equip|memory|weapon)'s slot (?<slot>\d+) .*"),
            ("err.needWearer", @"Rejected: this resonance needs a character.*"),
            ("err.awakeNotMax", @"(?:Rejected: )?The memory must be at its highest level and breakthrough.*"),
            ("err.awakeNoResonance", @"(?:Rejected: )?Resonance slot (?<slot>\d+) is empty; hypertuning needs its resonance.*"),
            ("err.awakeNotAwakeable", @"(?:Rejected: )?#(?<equip>\d+) cannot be hypertuned.*"),
            ("err.locked", @"(?:Rejected: )?#(?<equip>\d+) is locked.*"),
            ("err.inTeam", @"(?:Rejected: )?#(?<equip>\d+) is in a saved team or chip group.*"),
            ("err.suitChosen", @"This set is the chosen one; choose another set first\.?"),
            ("err.worn", @"(?:Rejected: )?#(?<equip>\d+) is worn by character (?<character>\d+).*"),
            ("err.cubPassiveSlots", @"(?:Rejected: )?This CUB can wear at most (?<max>\d+) support skills at its quality\.?"),
            ("err.cubMainSkill", @"(?:Rejected: )?Main skill (?<skill>\d+) is not one this CUB has unlocked\.?"),
            ("err.teamPositions", @"A team has three positions\.?"),
            ("err.noTeam", @"There is no (?:saved )?team (?<team>\d+)\.?"),
            ("err.teamEmpty", @"A team needs at least one character\.?"),
            ("err.teamNotOwned", @"The player does not have every character chosen\.?"),
            ("err.teamDuplicate", @"A character can only be in one position\.?"),
            ("err.teamLeader", @"The leader and the first fighter must be filled positions\.?"),
            ("err.cubSkillUnknown", @"(?:Rejected: )?This CUB has no support skill (?<skill>\d+)\.?"));

        static (string, Regex)[] Build(params (string Kind, string Pattern)[] rows) =>
            rows.Select(row => (row.Kind, new Regex("^" + row.Pattern + "$", RegexOptions.CultureInvariant | RegexOptions.Singleline))).ToArray();

        /// <summary>The kind and values of a history note, or null when the note is not one the tool writes.</summary>
        public static ToolTextInfo? Note(string? note)
        {
            if (string.IsNullOrWhiteSpace(note))
                return null;
            foreach ((string kind, Regex pattern) in Plain)
            {
                Match plain = pattern.Match(note);
                if (plain.Success)
                    return new ToolTextInfo(kind, Values(pattern, plain, null));
            }
            Match prefix = Prefix.Match(note);
            if (!prefix.Success)
                return null;
            string rest = note[prefix.Length..];
            foreach ((string kind, Regex pattern) in Notes)
            {
                Match match = pattern.Match(rest);
                if (match.Success)
                    return new ToolTextInfo(kind, Values(pattern, match, prefix.Groups["uid"].Value));
            }
            return null;
        }

        /// <summary>The kind and values of a refusal's detail, or null when the page should show the text as it is.</summary>
        public static ToolTextInfo? Error(string? message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return null;
            foreach ((string kind, Regex pattern) in Errors)
            {
                Match match = pattern.Match(message.Trim());
                if (match.Success)
                    return new ToolTextInfo(kind, Values(pattern, match, null));
            }
            return null;
        }

        static Dictionary<string, string> Values(Regex pattern, Match match, string? uid)
        {
            Dictionary<string, string> values = new();
            if (uid is not null)
                values["uid"] = uid;
            foreach (string name in pattern.GetGroupNames())
            {
                if (int.TryParse(name, out _))
                    continue;
                Group group = match.Groups[name];
                if (group.Success)
                    values[name] = group.Value;
            }
            return values;
        }
    }
}
