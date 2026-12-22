sanity-menu-sanity-title = Sanity
sanity-menu-sanity-desc-1 = Represents your character's wellbeing. Low sanity makes you susceptible to breakdowns.
sanity-menu-sanity-desc-2 = Raised by eating good food, drinking spirits, drugging yourself and smoking.

sanity-menu-insight-title = Insight
sanity-menu-insight-desc-1 = Represents your learnings and observations from experience.
sanity-menu-insight-desc-2 = Raised by taking sanity damage.

sanity-menu-style-title = Style
sanity-menu-style-desc-1 = Represents how stylish your character is. Good clothes do more than make you look good.
sanity-menu-style-desc-2 = Increases the amount of insight received. Raises your sanity thresholds.

sanity-menu-desire-title = Desire
sanity-menu-desire-desc = Once you gain insight you will need to fulfill a desire to cash in on it.
sanity-menu-desire-none = You currently have no desires.

sanity-focus-button-text = Focus Insight
sanity-focus-button-tooltip-ready = Claim your completed rest (1.0x gain modifier).
sanity-focus-button-tooltip-early = Focus insight early without completing your desire (0.75x gain modifier).
sanity-focus-button-tooltip-unavailable = Accumulate 100 insight or complete a desire to focus.

sanity-radial-focus-internally = Focus Internally
sanity-radial-cancel-focus = Don't use focus

entity-effect-guidebook-give-sanity =
    { $chance ->
        [1] { $deltasign ->
                [1] Restores
                *[-1] Reduces
            }
        *[other]
            { $deltasign ->
                [1] restore
                *[-1] reduce
            }
    } { $amount } sanity
