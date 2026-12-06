use rpt_formula::eval::{Date, Time};
use serde::Deserialize;

#[derive(Deserialize)]
pub(super) struct SavedReportClock {
    day: i32,
    seconds: i32,
}

impl SavedReportClock {
    pub(super) fn date(&self) -> Date {
        let day = i64::from(self.day);
        // Crystal switches to the Gregorian calendar on 15 October 1582.
        if day >= 2_299_160 {
            return Date::from_julian_serial(day);
        }

        // Convert the earlier Julian day to a year counted from March, then to January.
        // In the stored calendar day 0 is 1 January 4713 BC and day 1721423 is 1 January AD 1.
        let julian = day + if day < 1_721_423 { -365 } else { 1 };
        let march_days = julian + 32_082;
        let years = (4 * march_days + 3).div_euclid(1_461);
        let day_of_year = march_days - (1_461 * years).div_euclid(4);
        let month = (5 * day_of_year + 2) / 153;
        let january_or_february = month / 10;
        Date::new(
            (years - 4_800 + january_or_february) as i32,
            (month + 3 - 12 * january_or_february) as u8,
            (day_of_year - (153 * month + 2) / 5 + 1) as u8,
        )
    }

    pub(super) fn time(&self) -> Option<Time> {
        // A stored clock can exceed 24 hours. SAP preserves that hour when reading the field.
        let seconds = u32::try_from(self.seconds).ok()?;
        Some(Time::new(
            u8::try_from(seconds / 3_600).ok()?,
            (seconds / 60 % 60) as u8,
            (seconds % 60) as u8,
        ))
    }
}
