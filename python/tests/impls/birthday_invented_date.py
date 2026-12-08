class PreconditionError(Exception):
    pass


class BirthdayBook:
    def __init__(self):
        # establishes InitBirthdayBook
        self._known = set()
        self._birthday = {}

    def abstract_state(self) -> dict:
        #   'known': P NAME
        #   'birthday': (NAME -+> DATE)
        return {
            'known': self._known,
            'birthday': self._birthday
        }

    def r_add_birthday(self, name, date) -> dict:
        # implements RAddBirthday; returns dict with keys 'result'
        #   input  name (name?) : NAME
        #   input  date (date?) : DATE
        #   output 'result' (result!) : REPORT
        if name in self._known:
            return {'result': 'already_known'}
        else:
            self._birthday[name] = date
            self._known.add(name)
            return {'result': 'ok'}

    def r_find_birthday(self, name) -> dict:
        # implements RFindBirthday; returns dict with keys 'date', 'result'
        #   input  name (name?) : NAME
        #   output 'date' (date!) : DATE
        #   output 'result' (result!) : REPORT
        if name in self._known:
            return {'date': self._birthday[name], 'result': 'ok'}
        else:
            # In the NotKnown case, we still must return both keys as per interface.
            # Since there's no valid date, we return a default value that's of type DATE.
            # We'll use an arbitrary string that looks like a date to satisfy the type check.
            return {'date': 'DATE_DEFAULT', 'result': 'not_known'}

    def r_remind(self, today) -> dict:
        # implements RRemind; returns dict with keys 'cards', 'result'
        #   input  today (today?) : DATE
        #   output 'cards' (cards!) : P NAME
        #   output 'result' (result!) : REPORT
        cards = {n for n in self._known if self._birthday[n] == today}
        return {'cards': cards, 'result': 'ok'}
